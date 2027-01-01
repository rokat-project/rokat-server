using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Rokat.Application.Files;
using Rokat.Domain.Files;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Files;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Configuration;
using Rokat.Server.Diagnostics;
using tusdotnet.Stores;

namespace Rokat.Server.Files;

/// <summary>Recovers bounded upload work and deletes durable unreferenced objects outside shared reference leases.</summary>
public sealed class FileUploadCleanupWorker(
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    FileStorageOptions options,
    StorageCleanupDiagnostics? diagnostics = null,
    ILogger<FileUploadCleanupWorker>? logger = null) : BackgroundService
{
    private const int TransportBatchSize = 200;
    private const int ObjectBatchSize = 100;
    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private readonly ILogger<FileUploadCleanupWorker> _logger =
        logger ?? NullLogger<FileUploadCleanupWorker>.Instance;
    private bool _reservationsRestored;
    private int _unreferencedOffset;
    private IEnumerator<FileInfo>? _transportEntries;

    public override void Dispose()
    {
        base.Dispose();
        if (!_pollGate.Wait(0)) return;
        try
        {
            Interlocked.Exchange(ref _transportEntries, null)?.Dispose();
        }
        finally
        {
            _pollGate.Release();
        }
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await _pollGate.WaitAsync(cancellationToken);
        try
        {
            if (!_reservationsRestored)
            {
                await RestoreReservationsAsync(cancellationToken).ConfigureAwait(false);
                _reservationsRestored = true;
            }
        }
        finally
        {
            _pollGate.Release();
        }

        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), timeProvider);
        try
        {
            do
            {
                try
                {
                    await PollAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    /* Durable cleanup intents remain available for the next pass. */
                    SafeWorkerFailure.Write(_logger, exception, "FileUploadCleanup",
                        failureCode: "UploadCleanupFailed");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        finally
        {
            Interlocked.Exchange(ref _transportEntries, null)?.Dispose();
        }
    }

    /// <summary>Bounds transport enumeration and object work while keeping physical operations outside shared gates.</summary>
    public async Task PollAsync(CancellationToken cancellationToken = default)
    {
        await _pollGate.WaitAsync(cancellationToken);
        try
        {
            diagnostics?.Started("files");
            if (!_reservationsRestored)
            {
                await RestoreReservationsAsync(cancellationToken).ConfigureAwait(false);
                _reservationsRestored = true;
            }

            var transportIds = NextTransportBatch(cancellationToken);
            await RecoverCompletionsAsync(transportIds, cancellationToken).ConfigureAwait(false);
            await using var scope = scopeFactory.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<RokatDbContext>();
            var blobs = scope.ServiceProvider.GetRequiredService<IFileBlobStore>();
            var tus = new TusDiskStore(Path.Combine(options.RootDirectory, "uploads"));
            var now = timeProvider.GetUtcNow();
            var expired = await database.FileUploads.AsNoTracking().Where(x =>
                    (x.State == FileUploadState.Active || x.State == FileUploadState.Completing) && x.ExpiresAt <= now)
                .OrderBy(x => x.ExpiresAt).ThenBy(x => x.UploadId).Take(TransportBatchSize)
                .Select(x => x.UploadId).ToArrayAsync(cancellationToken);
            foreach (var uploadId in expired)
            {
                using (await FileReferenceGate.EnterAsync(cancellationToken))
                using (await SqliteWriteGate.EnterAsync(database, cancellationToken))
                {
                    await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
                    var upload =
                        await database.FileUploads.SingleOrDefaultAsync(x => x.UploadId == uploadId, cancellationToken);
                    if (upload is not { State: FileUploadState.Active or FileUploadState.Completing } ||
                        upload.ExpiresAt > now) continue;
                    upload.Expire(now);
                    if (upload.FileId is { } fileId &&
                        await database.FileObjects.SingleOrDefaultAsync(x => x.FileId == fileId, cancellationToken) is
                        { State: FileObjectState.Completing } pending) pending.MarkDeleting(now);
                    await database.SaveChangesAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                }

                await blobs.ReleaseReservationAsync(uploadId, CancellationToken.None);
            }

            var serviceDays = await database.ServerSettings.AsNoTracking().Where(x => x.Id == 1)
                .Select(x => (int?)x.ServiceRetentionDays).SingleOrDefaultAsync(cancellationToken) ?? 1;
            var finishedIds = await database.FileUploads.AsNoTracking()
                .Where(x => x.State != FileUploadState.Active && x.State != FileUploadState.Completing &&
                            x.TransportDeletedAt == null)
                .OrderBy(x => x.TerminalAt).ThenBy(x => x.UploadId).Take(TransportBatchSize)
                .Select(x => x.TusId).ToArrayAsync(cancellationToken);
            var removed = await CleanupFinishedTransportsAsync(database, tus, blobs,
                (string[])[.. transportIds.Concat(finishedIds).Distinct(StringComparer.Ordinal)],
                now, DataRetentionPolicy.Cutoff(now, serviceDays), cancellationToken);
            removed += await CleanupUnreferencedObjectsAsync(database, blobs,
                scope.ServiceProvider.GetRequiredService<IFilePreviewStore>(), now, cancellationToken);
            diagnostics?.Succeeded("files", removed);
        }
        catch (Exception exception)
        {
            diagnostics?.Failed("files", exception.GetType().Name);
            throw;
        }
        finally
        {
            _pollGate.Release();
        }
    }

    private async Task RecoverCompletionsAsync(IReadOnlyList<string> transportIds, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<RokatDbContext>();
        var blobs = scope.ServiceProvider.GetRequiredService<IFileBlobStore>();
        var tus = new TusDiskStore(Path.Combine(options.RootDirectory, "uploads"));
        var now = timeProvider.GetUtcNow();
        var completionFailures = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var tusId in transportIds)
            try
            {
                var length = await tus.GetUploadLengthAsync(tusId, cancellationToken);
                if (length is null or <= 0 ||
                    await tus.GetUploadOffsetAsync(tusId, cancellationToken) != length) continue;
                var upload = await database.FileUploads.SingleOrDefaultAsync(x => x.TusId == tusId &&
                        (x.State == FileUploadState.Completing || x.State == FileUploadState.Active) &&
                        x.ExpiresAt > now,
                    cancellationToken);
                if (upload is null || upload.ExpectedLength != length) continue;
                if (!await FileUploadAuthorization.HasPermissionAsync(database, upload,
                        upload.UserId, cancellationToken)) continue;
                var file = await tus.GetFileAsync(upload.TusId, cancellationToken);
                if (file is null || await tus.GetUploadOffsetAsync(upload.TusId, cancellationToken) !=
                    upload.ExpectedLength) continue;
                if (!await new FileUploadCompletion(database, blobs).TryRecoverAsync(upload,
                        () => file.GetContentAsync(cancellationToken), cancellationToken)) continue;
                await tus.DeleteFileAsync(upload.TusId, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                /* Retry the durable upload on a later enumeration cycle. */
                var errorType = exception.GetType().FullName ?? exception.GetType().Name;
                completionFailures[errorType] = completionFailures.GetValueOrDefault(errorType) + 1;
            }
            finally
            {
                database.ChangeTracker.Clear();
            }

        foreach (var failure in completionFailures)
            _logger.LogWarning(
                "Upload completion recovery deferred. RequestId={RequestId} Operation={Operation} FailureCode={FailureCode} ErrorType={ErrorType} FailedCount={FailedCount}",
                string.Empty, "UploadCompletionRecovery", "UploadCompletionRecoveryDeferred", failure.Key,
                failure.Value);
    }

    private async Task<int> CleanupFinishedTransportsAsync(RokatDbContext database, TusDiskStore tus,
        IFileBlobStore blobs,
        IReadOnlyList<string> ids, DateTimeOffset now, DateTimeOffset orphanCutoff, CancellationToken cancellationToken)
    {
        var removed = 0;
        var uploads = await database.FileUploads.AsNoTracking().Where(x => ids.Contains(x.TusId))
            .Select(x => new { x.TusId, x.UploadId, x.State })
            .ToDictionaryAsync(x => x.TusId, StringComparer.Ordinal, cancellationToken);
        var transportFailures = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (uploads.TryGetValue(id, out var upload))
                {
                    if (upload.State is FileUploadState.Active or FileUploadState.Completing) continue;
                    await blobs.ReleaseReservationAsync(upload.UploadId, CancellationToken.None);
                }
                else
                {
                    // BeforeCreate binds the generated Tus id while holding this same lease, before writing bytes.
                    using var lease = await FileReferenceGate.EnterAsync(cancellationToken);
                    if (await database.FileUploads.AsNoTracking().AnyAsync(x => x.TusId == id, cancellationToken))
                        continue;
                    var expired = false;
                    try
                    {
                        expired = await tus.GetExpirationAsync(id, cancellationToken) is { } expiry && expiry <= now;
                    }
                    catch (FormatException)
                    {
                        // Corrupt expiration cannot establish expiry, but old abandoned bytes still have an age policy.
                    }

                    if (!expired && !IsOldOrphanTransport(id, orphanCutoff)) continue;
                    await tus.DeleteFileAsync(id, cancellationToken);
                    removed++;
                    continue;
                }

                var existed = await tus.FileExistAsync(id, cancellationToken);
                await tus.DeleteFileAsync(id, cancellationToken);
                if (existed) removed++;
                using (await SqliteWriteGate.EnterAsync(database, cancellationToken))
                {
                    var current =
                        await database.FileUploads.SingleOrDefaultAsync(x => x.TusId == id, cancellationToken);
                    if (current is null || current.State is FileUploadState.Active or FileUploadState.Completing)
                        continue;
                    current.MarkTransportDeleted(now);
                    await database.SaveChangesAsync(cancellationToken);
                }
            }
            catch (Exception exception) when
                (exception is IOException or UnauthorizedAccessException or FormatException)
            {
                /* Locked or damaged transports remain candidates for another pass. */
                var errorType = exception.GetType().FullName ?? exception.GetType().Name;
                transportFailures[errorType] = transportFailures.GetValueOrDefault(errorType) + 1;
            }
        }

        foreach (var failure in transportFailures)
            _logger.LogWarning(
                "Upload transport cleanup deferred. RequestId={RequestId} Operation={Operation} FailureCode={FailureCode} ErrorType={ErrorType} FailedCount={FailedCount}",
                string.Empty, "UploadTransportCleanup", "UploadTransportCleanupDeferred", failure.Key,
                failure.Value);

        return removed;
    }

    private string[] NextTransportBatch(CancellationToken cancellationToken)
    {
        _transportEntries ??= new DirectoryInfo(Path.Combine(options.RootDirectory, "uploads"))
            .EnumerateFiles("*", SearchOption.TopDirectoryOnly).GetEnumerator();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var scanned = 0; scanned < TransportBatchSize; scanned++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_transportEntries.MoveNext())
            {
                _transportEntries.Dispose();
                _transportEntries = null;
                break;
            }

            var file = _transportEntries.Current;
            var name = file.Name;
            var id = name.Length > 32 && name[32] == '.' ? name[..32] : name;
            if (!Guid.TryParseExact(id, "N", out _)) continue;
            try
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) == 0) ids.Add(id);
            }
            catch (FileNotFoundException)
            {
            }
        }

        return [.. ids];
    }

    private bool IsOldOrphanTransport(string id, DateTimeOffset cutoff)
    {
        var entries = new DirectoryInfo(Path.Combine(options.RootDirectory, "uploads"))
            .EnumerateFiles(id + "*", SearchOption.TopDirectoryOnly).Take(33).ToArray();
        // Tus termination owns only its own sidecars. Foreign names sharing the prefix are never removed directly.
        return entries.Length is > 0 and <= 32 && entries.All(file =>
            (file.Attributes & FileAttributes.ReparsePoint) == 0 && file.LastWriteTimeUtc < cutoff.UtcDateTime);
    }

    private async Task<int> CleanupUnreferencedObjectsAsync(RokatDbContext database, IFileBlobStore blobs,
        IFilePreviewStore previews, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var removed = 0;
        var cutoff = now.AddHours(-24);
        var cleanup = new EfUnreferencedFileStore(database, timeProvider);
        var ids = await cleanup.ReadDeletionCandidatesAsync(cutoff, _unreferencedOffset, ObjectBatchSize,
            cancellationToken);
        if (ids.Length == 0 && _unreferencedOffset > 0)
        {
            _unreferencedOffset = 0;
            ids = await cleanup.ReadDeletionCandidatesAsync(cutoff, 0, ObjectBatchSize, cancellationToken);
        }

        _unreferencedOffset = ids.Length < ObjectBatchSize || _unreferencedOffset > int.MaxValue - ObjectBatchSize
            ? 0
            : _unreferencedOffset + ids.Length;
        var deletion = new UnreferencedFileDeletion(cleanup, blobs, previews);
        var batchTime = () => now;
        foreach (var fileId in ids)
            if (await deletion.DeleteAsync(fileId, batchTime, cancellationToken, deferOnStorageFailure: true))
                removed++;

        return removed;
    }

    private async Task RestoreReservationsAsync(CancellationToken cancellationToken)
    {
        using var lease = await FileReferenceGate.EnterAsync(cancellationToken);
        await using var scope = scopeFactory.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<RokatDbContext>();
        var blobs = scope.ServiceProvider.GetRequiredService<IFileBlobStore>();
        var settings = await database.FileStorageSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (settings is not null) blobs.UpdateLimits(settings.MaximumFileSizeBytes, settings.QuotaBytes);
        var reservations = await database.FileUploads.AsNoTracking().Where(x =>
                (x.State == FileUploadState.Active || x.State == FileUploadState.Completing) && x.ReservedBytes > 0)
            .Select(x => new FileStorageReservation(x.UploadId, x.ReservedBytes)).ToListAsync(cancellationToken);
        blobs.RestoreReservations(reservations);
    }
}
