using Microsoft.EntityFrameworkCore;
using Rokat.Application.Files;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Server.Files;

/// <summary>Processes bounded preview work and repairs storage at startup and infrequent control passes.</summary>
public sealed class FilePreviewWorker(
    IServiceScopeFactory scopes,
    ILogger<FilePreviewWorker> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromMinutes(5);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private DateTimeOffset? _nextReconcileAt;
    private DateTimeOffset? _lastObservedAt;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var processed = 0;
            try
            {
                processed = await PollAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (FilePreviewInfrastructureException exception)
            {
                Diagnostics.SafeWorkerFailure.Write(logger, exception, "PreviewToolsUnavailable");
                await Task.Delay(TimeSpan.FromMinutes(1), _clock, stoppingToken);
            }
            catch (Exception exception)
            {
                Diagnostics.SafeWorkerFailure.Write(logger, exception, "FilePreviewProcessing");
            }

            await Task.Delay(processed > 0 ? TimeSpan.FromMilliseconds(50) : TimeSpan.FromSeconds(1), _clock,
                stoppingToken);
        }
    }

    /// <summary>Serializes queue admission with startup/control repair so overlapping polls cannot remove promoted bytes.</summary>
    public async Task<int> PollAsync(CancellationToken cancellationToken = default)
    {
        await _pollGate.WaitAsync(cancellationToken);
        try
        {
            using var scope = scopes.CreateScope();
            var services = scope.ServiceProvider;
            var database = services.GetRequiredService<RokatDbContext>();
            var previews = services.GetRequiredService<IFilePreviewStore>();
            var now = _clock.GetUtcNow();
            if (_nextReconcileAt is null || now >= _nextReconcileAt.Value ||
                (_lastObservedAt is { } previous && now < previous))
            {
                // Only derivative publication waits for this storage scan; ordinary chat and
                // reference transitions never hold their shared leases across preview I/O.
                using var previewLease = await FilePreviewGate.EnterAsync(cancellationToken);
                // Only the preview gate can publish a new key. A concurrent deletion can leave
                // a redundant key in this pass, but cannot make a newly published file an orphan.
                await InvalidatePreviewsAsync(database, null, cancellationToken);
                var live = await database.FileObjects.AsNoTracking().Where(x =>
                        x.State != FileObjectState.Deleted && x.PreviewStorageKey != null)
                    .Select(x => x.PreviewStorageKey!).ToHashSetAsync(cancellationToken);
                var missing = await previews.ReconcileAsync(live, cancellationToken);
                if (missing.Count > 0) await InvalidatePreviewsAsync(database, missing, cancellationToken);

                _nextReconcileAt = _clock.GetUtcNow() + ReconcileInterval;
            }

            _lastObservedAt = now;
            return await new FilePreviewProcessor(database, services.GetRequiredService<IFilePreviewGenerator>(),
                services.GetRequiredService<IFileBlobStore>(), previews, _clock,
                services.GetRequiredService<ILogger<FilePreviewProcessor>>()).ProcessBatchAsync(cancellationToken);
        }
        finally
        {
            _pollGate.Release();
        }
    }

    /// <summary>Scans outside shared gates and rechecks each bounded write by primary key.</summary>
    private static async Task InvalidatePreviewsAsync(RokatDbContext database, IReadOnlySet<string>? missing,
        CancellationToken token)
    {
        const int scanSize = 1024;
        const int writeSize = 128;
        var ready = database.FileObjects.Where(file => file.State == FileObjectState.Ready);
        var candidates = missing is null
            ? ready.Where(file => file.PreviewVersion != GeneratedFilePreview.Version)
            : ready.Where(file => file.PreviewState == FilePreviewState.Ready && file.PreviewStorageKey != null);
        // A few missing keys are cheaper to filter in SQL. For a large outage, scan once
        // instead of rescanning the unindexed storage key for every batch of 128.
        var scan = candidates.AsNoTracking();
        if (missing is { Count: <= writeSize })
        {
            var keys = missing.ToArray();
            scan = scan.Where(file => Enumerable.Contains(keys, file.PreviewStorageKey!));
        }

        Guid? after = null;
        while (true)
        {
            var page = after is { } cursor ? scan.Where(file => file.FileId.CompareTo(cursor) > 0) : scan;
            var rows = await page.OrderBy(file => file.FileId).Take(scanSize)
                .Select(file => new { file.FileId, file.PreviewStorageKey }).ToListAsync(token);
            foreach (var ids in rows.Where(row => missing is null || missing.Contains(row.PreviewStorageKey!))
                         .Select(row => row.FileId).Chunk(writeSize))
            {
                using var referenceLease = await FileReferenceGate.EnterAsync(token);
                using var writeLease = await SqliteWriteGate.EnterAsync(database, token);
                var files = await candidates.Where(file => Enumerable.Contains(ids, file.FileId)).ToListAsync(token);
                foreach (var file in files)
                    if (missing is null || missing.Contains(file.PreviewStorageKey!))
                        file.InvalidatePreview(GeneratedFilePreview.Version);
                await database.SaveChangesAsync(token);
                foreach (var file in files) database.Entry(file).State = EntityState.Detached;
            }

            if (rows.Count < scanSize) return;
            after = rows[^1].FileId;
        }
    }
}
