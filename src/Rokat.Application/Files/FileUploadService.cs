using Rokat.Application.Channels;
using Rokat.Application.Security;
using Rokat.Domain.Files;
using Channel = Rokat.Domain.Channels.Channel;

namespace Rokat.Application.Files;

/// <summary>Loads and commits upload intent state and its unfinished physical object for the upload scenarios.</summary>
public interface IFileUploadStore
{
    Task<FileUpload?> FindAsync(Guid uploadId, CancellationToken ct);
    Task<FileUpload?> FindByIdempotencyKeyAsync(Guid userId, string key, CancellationToken ct);
    Task<(int Count, long ReservedBytes)> GetPendingUsageAsync(Guid userId, CancellationToken ct);
    Task<Channel?> FindChannelAsync(Guid channelId, CancellationToken ct);

    Task<FileUpload> CancelAsAdministratorAsync(SessionPrincipal actor, Guid uploadId, DateTimeOffset at,
        CancellationToken ct);

    Task AddAsync(FileUpload upload, CancellationToken ct);
    Task<FileObject?> FindFileAsync(Guid fileId, CancellationToken ct);
    Task SaveAsync(CancellationToken ct);
}

/// <summary>Commits machine upload intents while rechecking the exact bot session and current grant inside their write transaction.</summary>
public interface IBotFileUploadStore
{
    Task AddForBotAsync(FileUpload upload, SessionPrincipal actor, CancellationToken cancellationToken);
}

/// <summary>Removes the resumable transport resource without exposing its disk implementation to application scenarios.</summary>
public interface IFileUploadTransportCleaner
{
    Task DeleteAsync(string transportId, CancellationToken ct);
}

/// <summary>Authorizes upload intents and coordinates quota reservations, durable cancellation and transport cleanup.</summary>
public sealed class FileUploadService(
    ChannelAuthorizationService authorization,
    IFileUploadStore store,
    IFileBlobStore blobs,
    IFileUploadTransportCleaner transport,
    TimeProvider clock,
    TimeSpan unfinishedLifetime,
    IUnreferencedFileStore unreferenced,
    IFileUploadAdmission? admission = null)
{
    private readonly TimeSpan _unfinishedLifetime = unfinishedLifetime > TimeSpan.Zero
        ? unfinishedLifetime
        : throw new ArgumentOutOfRangeException(nameof(unfinishedLifetime));

    public Task<FileUpload> CreateAsync(Guid actorId, FileUploadSpecification specification,
        string? idempotencyKey, CancellationToken ct = default)
    {
        return CreateCoreAsync(actorId, null, specification, idempotencyKey, ct);
    }

    public Task<FileUpload> CreateForBotAsync(SessionPrincipal actor, FileUploadSpecification specification,
        string? idempotencyKey, CancellationToken ct = default)
    {
        return !actor.IsBot
            ? throw new TextChannelException("Forbidden", "An authenticated bot session is required.")
            : CreateCoreAsync(actor.UserId, actor, specification, idempotencyKey, ct);
    }

    private async Task<FileUpload> CreateCoreAsync(Guid actorId, SessionPrincipal? machine,
        FileUploadSpecification specification, string? idempotencyKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(specification);
        using var lease = await FileReferenceGate.EnterAsync(ct);
        await RequireUploadPermissionAsync(actorId, specification, ct);
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            var previous = await store.FindByIdempotencyKeyAsync(actorId, idempotencyKey.Trim(), ct);
            if (previous is not null)
            {
                previous.RequireSameIntent(specification);
                return previous;
            }
        }

        if (admission is not null) await admission.RequireNewUploadAsync(ct);
        if (specification.ExpectedLength > blobs.MaximumFileSizeBytes)
            throw new ArgumentOutOfRangeException(nameof(specification), "The file exceeds the configured limit.");
        if (specification.ExpectedLength > blobs.QuotaBytes)
            throw new FileStorageQuotaExceededException(specification.ExpectedLength, blobs.QuotaBytes);
        // The file-reference gate serializes this check with reservation and durable intent creation.
        // Idempotent retries above keep their existing reservation and never consume another slot.
        var pending = await store.GetPendingUsageAsync(actorId, ct);
        UploadReservationBudget.RequireCapacity(pending.Count, pending.ReservedBytes,
            specification.ExpectedLength, blobs.MaximumFileSizeBytes, blobs.QuotaBytes);

        var uploadId = Guid.NewGuid();
        var upload = new FileUpload(uploadId, uploadId.ToString("N"), actorId,
            specification.Purpose, specification.ChannelId, specification.FileName, specification.ContentType,
            specification.ExpectedLength, clock.GetUtcNow(), _unfinishedLifetime, idempotencyKey);
        await blobs.ReserveAsync(uploadId, specification.ExpectedLength, ct);
        try
        {
            if (machine is not null)
                await ((IBotFileUploadStore)store).AddForBotAsync(upload, machine, ct);
            else await store.AddAsync(upload, ct);
            return upload;
        }
        catch
        {
            await blobs.ReleaseReservationAsync(uploadId, CancellationToken.None);
            throw;
        }
    }

    public async Task CancelAsync(Guid actorId, Guid uploadId, CancellationToken ct = default)
    {
        FileUpload upload;
        using (await FileReferenceGate.EnterAsync(ct))
        {
            upload = await store.FindAsync(uploadId, ct) ??
                     throw new TextChannelException(ApiErrorCodes.FileNotFound, "The upload was not found.");
            upload.RequireOwner(actorId);
            var pending = upload.FileId is { } fileId ? await store.FindFileAsync(fileId, ct) : null;
            upload.Cancel(clock.GetUtcNow());
            if (pending is { State: FileObjectState.Completing }) pending.MarkDeleting(clock.GetUtcNow());
            await store.SaveAsync(ct);
        }

        await CleanupCancelledAsync(upload, ct);
    }

    public async Task CancelAsAdministratorAsync(SessionPrincipal actor, Guid uploadId, CancellationToken ct = default)
    {
        FileUpload upload;
        using (await FileReferenceGate.EnterAsync(ct))
        {
            upload = await store.CancelAsAdministratorAsync(actor, uploadId, clock.GetUtcNow(), ct);
        }

        await CleanupCancelledAsync(upload, ct);
    }

    private async Task CleanupCancelledAsync(FileUpload upload, CancellationToken ct)
    {
        var uploadId = upload.UploadId;
        await blobs.ReleaseReservationAsync(uploadId, CancellationToken.None);
        // Cancellation is durable and blocks new preparation. A running copy still owns both files.
        // The cleanup worker reclaims the cancelled transport and deleting object after the writer exits.
        if (FileReferenceGate.IsPreparing(uploadId)) return;
        if (upload.FileId is { } fileId &&
            await unreferenced.BeginDeletionAsync(fileId, clock.GetUtcNow(), ct) is { } pending)
        {
            await blobs.DeleteAsync(pending.StorageKey, ct);
            await unreferenced.CompleteDeletionAsync(fileId, clock.GetUtcNow(), ct);
        }

        await transport.DeleteAsync(upload.TusId, ct);
    }

    private async Task RequireUploadPermissionAsync(Guid actorId, FileUploadSpecification specification,
        CancellationToken ct)
    {
        if (specification.Purpose == FileUploadPurpose.Catalog)
        {
            await authorization.RequireServerAsync(actorId,
                FileUploadSpecification.RequiredPermissionsFor(specification.Purpose), ct);
            return;
        }

        var channelId = specification.ChannelId!.Value;
        var channel = await store.FindChannelAsync(channelId, ct) ??
                      throw new TextChannelException(ApiErrorCodes.ChannelNotFound, "The channel was not found.");
        var effective = await authorization.GetEffectiveAsync(actorId, channelId, ct);
        var required = FileUploadSpecification.RequiredPermissionsFor(specification.Purpose, channel.Type);
        if (!effective.Has(required))
            throw new TextChannelException(ApiErrorCodes.Forbidden, "File upload is not allowed in this channel.");
        ChannelRuleErrors.Apply(() => FileUploadSpecification.RequireChannel(specification.Purpose, channel));
    }
}
