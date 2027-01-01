using System.Data;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Files;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Files;

/// <summary>Promotes staged bytes after persisting their file identity, preserving a recoverable index across crashes.</summary>
public sealed class FileUploadCompletion(RokatDbContext database, IFileBlobStore blobs)
{
    public async Task CompleteAsync(FileUpload upload, Func<Task<Stream>> openContent,
        CancellationToken cancellationToken,
        Func<RokatDbContext, FileUpload, CancellationToken, Task>? authorize = null)
    {
        using var preparation = await FileReferenceGate.EnterUploadAsync(upload.UploadId, cancellationToken);
        await CompleteCoreAsync(upload, openContent, authorize, cancellationToken);
    }

    /// <summary>Attempts recovery only when no other operation owns the upload.</summary>
    public async Task<bool> TryRecoverAsync(FileUpload upload, Func<Task<Stream>> openContent,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!FileReferenceGate.TryEnterUpload(upload.UploadId, out var preparation)) return false;
        using (preparation)
            await CompleteCoreAsync(upload, openContent, null, cancellationToken);
        return true;
    }

    private async Task CompleteCoreAsync(FileUpload upload, Func<Task<Stream>> openContent,
        Func<RokatDbContext, FileUpload, CancellationToken, Task>? authorize,
        CancellationToken cancellationToken)
    {
        Guid fileId;
        FileObject entity;
        bool alreadyReady;
        using (await FileReferenceGate.EnterAsync(cancellationToken))
        using (await SqliteWriteGate.EnterAsync(database, cancellationToken))
        {
            await database.Entry(upload).ReloadAsync(cancellationToken);
            if (database.Entry(upload).State == EntityState.Detached)
                throw new InvalidOperationException("The upload was removed.");
            if (upload.State == FileUploadState.Completed) return;
            upload.RequireResumable(DateTimeOffset.UtcNow);
            fileId = upload.FileId ?? Guid.NewGuid();
            var existing = await database.FileObjects.SingleOrDefaultAsync(x => x.FileId == fileId, cancellationToken);
            if (existing is not null) await database.Entry(existing).ReloadAsync(cancellationToken);
            if (existing?.State == FileObjectState.Ready)
            {
                entity = existing;
                alreadyReady = true;
            }
            else
            {
                if (existing is null)
                {
                    existing = new FileObject(fileId, FileStorageKey.FromFileId(fileId),
                        upload.ExpectedLength, "pending", upload.UserId, DateTimeOffset.UtcNow);
                    existing.MarkCompleting();
                    database.FileObjects.Add(existing);
                }

                entity = existing;
                alreadyReady = false;
                // EF inserts the principal before updating the FK in the same transaction.
                // An unfinished object is never downloadable or eligible for previews.
                upload.BeginCompleting(fileId, DateTimeOffset.UtcNow);
                await database.SaveChangesAsync(cancellationToken);
            }
        }

        if (alreadyReady)
        {
            await FinalizeAsync(upload, entity, null, authorize, cancellationToken);
            return;
        }

        // Preparation can copy/hash/fsync a large file. The durable Completing identity
        // survives a crash, while cancellation and unrelated chat remain free to proceed.
        await using var content = await openContent();
        await using var prepared = await blobs.PrepareAsync(fileId, upload.UploadId, content, upload.ExpectedLength,
            cancellationToken);
        using (await FileReferenceGate.EnterAsync(cancellationToken))
        {
            if (!await IsPendingAsync(upload, fileId, cancellationToken)) return;
        }

        // The prepared object's local writer lease excludes physical deletion through the final DB recheck.
        // Disk publication never holds the shared reference or SQLite write lease.
        var stored = await prepared.CommitAsync(cancellationToken);
        await FinalizeAsync(upload, entity, stored, authorize, cancellationToken);
    }

    private async Task FinalizeAsync(FileUpload upload, FileObject entity, StoredFile? stored,
        Func<RokatDbContext, FileUpload, CancellationToken, Task>? authorize, CancellationToken ct)
    {
        using var reference = await FileReferenceGate.EnterAsync(ct);
        await using var transaction = await database.BeginChannelMutationAsync(ct, IsolationLevel.Serializable);
        if (!await IsPendingAsync(upload, entity.FileId, ct)) return;
        if (authorize is not null) await authorize(database, upload, ct);
        await FileUploadAuthorization.RequireCurrentPermissionsAsync(database, upload, ct);

        await database.Entry(entity).ReloadAsync(ct);
        if (database.Entry(entity).State == EntityState.Detached)
            throw new InvalidOperationException("The upload object was removed during preparation.");
        if (entity.State != (stored is null ? FileObjectState.Ready : FileObjectState.Completing))
            throw new InvalidOperationException("The upload object no longer has the expected state.");
        if (stored is not null) entity.RecordStored(stored.StorageKey, stored.Size, stored.Sha256);

        upload.Complete(entity.FileId, DateTimeOffset.UtcNow);
        await database.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        await blobs.ReleaseReservationAsync(upload.UploadId, CancellationToken.None);
    }

    private async Task<bool> IsPendingAsync(FileUpload upload, Guid fileId, CancellationToken ct)
    {
        await database.Entry(upload).ReloadAsync(ct);
        if (database.Entry(upload).State == EntityState.Detached)
            throw new InvalidOperationException("The upload was removed during preparation.");
        if (upload.State == FileUploadState.Completed) return false;
        upload.RequireResumable(DateTimeOffset.UtcNow);
        return upload.FileId != fileId
            ? throw new InvalidOperationException("The upload object changed during preparation.")
            : true;
    }
}
