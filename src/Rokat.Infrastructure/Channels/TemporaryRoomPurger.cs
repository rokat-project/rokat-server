using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Files;
using Rokat.Infrastructure.Media;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Permanently removes an expired temporary room and immediately reclaims its exclusively owned chat files.</summary>
public sealed class TemporaryRoomPurger(
    RokatDbContext database,
    IFileBlobStore blobs,
    IFilePreviewStore previews,
    ITemporaryRoomUploadCleaner uploads,
    ITemporaryRoomDeletionNotifier notifier,
    TimeProvider timeProvider)
{
    /// <summary>Recovers rooms left by a previous process before new admissions are accepted.</summary>
    public async Task DeleteAllAsync(CancellationToken cancellationToken = default)
    {
        var channelIds = await database.Channels.AsNoTracking().Where(x => x.TemporaryOwnerId != null)
            .Select(x => x.Id).ToArrayAsync(cancellationToken);
        foreach (var channelId in channelIds) await DeleteAsync(channelId, cancellationToken);
    }

    /// <summary>Requires the caller to hold the room gate and to have completed any preceding database transaction.</summary>
    public async Task DeleteAsync(Guid channelId, CancellationToken cancellationToken = default)
    {
        FileUpload[] roomUploads;
        FileObject[] orphanedFiles;
        using (await FileReferenceGate.EnterAsync(cancellationToken))
        await using (var transaction = await database.BeginChannelMutationAsync(cancellationToken))
        {
            database.ChangeTracker.Clear();
            var now = timeProvider.GetUtcNow();
            await MediaWriteCoordinator.LockChannelsAsync(database, [channelId], cancellationToken);
            if (!await database.Channels.AsNoTracking()
                    .AnyAsync(x => x.Id == channelId && x.TemporaryOwnerId != null, cancellationToken)) return;

            roomUploads = await database.FileUploads.Where(x => x.ChannelId == channelId)
                .ToArrayAsync(cancellationToken);
            var uploadIds = roomUploads.Select(x => x.UploadId).ToArray();
            var messageIds = database.Messages.Where(x => x.ChannelId == channelId).Select(x => x.Id);
            var fileIds = await database.MessageAttachments.Where(x => messageIds.Contains(x.MessageId))
                .Select(x => x.FileId)
                .Union(database.FileUploads.Where(x => x.ChannelId == channelId && x.FileId != null)
                    .Select(x => x.FileId!.Value)).ToArrayAsync(cancellationToken);

            // Outbox rows, poll definitions/options/ballots and selections cascade from these principals.
            await new SqliteChannelMessageDeletion(database).DeleteAsync([channelId],
                MessageCommandReceiptScope.Channel, clearIncomingReplies: false, preserveEventScope: null,
                cancellationToken);
            await database.MediaRestrictions.Where(x => x.ChannelId == channelId).ExecuteDeleteAsync(cancellationToken);
            await database.ChannelRoleOverwrites.Where(x => x.ChannelId == channelId)
                .ExecuteDeleteAsync(cancellationToken);
            await database.AuditEntries.Where(x => x.TargetId == channelId).ExecuteDeleteAsync(cancellationToken);

            // A locked transport retains a terminal, room-independent cleanup record for the regular worker.
            // Clearing FileId also prevents an unfinished completion from publishing an expired attachment.
            foreach (var upload in roomUploads) upload.RetireFromDeletedChannel(channelId, now);
            await database.SaveChangesAsync(cancellationToken);

            orphanedFiles = await database.FileObjects
                .Where(x => Enumerable.Contains(fileIds, x.FileId))
                .Where(x => !database.CatalogFiles.Any(c => c.FileId == x.FileId) &&
                            !database.MessageAttachments.Any(a => a.FileId == x.FileId) &&
                            !database.FileUploads.Any(u => u.FileId == x.FileId &&
                                                           !Enumerable.Contains(uploadIds, u.UploadId)))
                .ToArrayAsync(cancellationToken);
            foreach (var file in orphanedFiles) file.MarkDeleting(now);
            await database.SaveChangesAsync(cancellationToken);
            await database.Channels.Where(x => x.Id == channelId && x.TemporaryOwnerId != null)
                .ExecuteDeleteAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        database.ChangeTracker.Clear();
        // The closed room must never depend on a disconnected HTTP caller completing cleanup.
        try
        {
            await notifier.DeletedAsync(channelId, CancellationToken.None);
        }
        catch
        {
            // A reconnect bootstrap repairs a missed notification without resurrecting the deleted room.
        }

        await DeleteTransportsAsync(roomUploads);
        await DeleteFilesAsync(orphanedFiles);
    }

    private async Task DeleteTransportsAsync(IEnumerable<FileUpload> roomUploads)
    {
        foreach (var upload in roomUploads)
        {
            await blobs.ReleaseReservationAsync(upload.UploadId, CancellationToken.None);
            try
            {
                await uploads.DeleteAsync(upload.TusId, CancellationToken.None);
                using var writeLease = await SqliteWriteGate.EnterAsync(database, CancellationToken.None);
                await database.FileUploads.Where(x => x.UploadId == upload.UploadId &&
                                                      x.State == FileUploadState.Cancelled && x.ChannelId == null)
                    .ExecuteDeleteAsync(CancellationToken.None);
            }
            catch (IOException)
            {
                // The persistent cancelled upload is retried by FileUploadCleanupWorker.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private async Task DeleteFilesAsync(IEnumerable<FileObject> files)
    {
        var deletion = new UnreferencedFileDeletion(new EfUnreferencedFileStore(database), blobs, previews);
        foreach (var file in files)
            try
            {
                await deletion.DeleteAsync(file.FileId, timeProvider.GetUtcNow, CancellationToken.None);
            }
            catch (IOException)
            {
                // Read leases can outlive the room; the durable Deleting row keeps cleanup retryable.
            }
            catch (UnauthorizedAccessException)
            {
            }
    }
}
