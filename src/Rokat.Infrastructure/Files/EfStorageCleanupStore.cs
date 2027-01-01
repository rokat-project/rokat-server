using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Files;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Bots;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Files;

/// <summary>Atomically removes a storage category's references, message revisions and profile images before physical cleanup.</summary>
public sealed class EfStorageCleanupStore(RokatDbContext database, AvatarFileStorage avatars, TimeProvider clock)
    : IStorageCleanupStore
{
    private const int BatchSize = 128;

    public async Task<StorageCleanupPlan> PrepareAsync(AdministrationPrincipal actor, string category,
        CancellationToken ct)
    {
        if (!FileStorageInventory.Categories.Contains(category, StringComparer.Ordinal))
            throw new ArgumentException("Unknown storage category.", nameof(category));
        using var referenceLease = await FileReferenceGate.EnterAsync(ct);
        await using var transaction = await database.BeginChannelMutationAsync(ct);
        var actorId = await AdministrationStoreAccess.RequireAsync(database, actor.SessionId,
            ChannelPermission.ManageStorageLimits, clock, ct);
        if (actorId != actor.UserId) throw new SessionRevokedException();
        var now = clock.GetUtcNow();
        var profileKeys = new List<string>();
        var previewKeys = new List<string>();
        var fileIds = new List<Guid>();
        var protection = new AdministrationProtection(database);

        if (category == "profiles")
        {
            var users = await database.Users
                .Where(user => user.AvatarStorageKey != null || user.BannerStorageKey != null)
                .ToListAsync(ct);
            await protection.RequireAllAsync(actorId, (Guid[])[.. users.Select(user => user.Id)], true, ct);
            foreach (var user in users)
            {
                if (user.AvatarStorageKey is { } avatar)
                {
                    profileKeys.Add(avatar);
                    user.ClearAvatar(user.AvatarVersion);
                }

                if (user.BannerStorageKey is not { } banner) continue;

                profileKeys.Add(banner);
                user.ClearBanner();
            }
        }
        else
        {
            // Inventory assigns each original to one accounting category. Cleanup must select
            // references independently because an original can belong to several categories.
            var ready = database.FileObjects.AsNoTracking().Where(file => file.State == FileObjectState.Ready);
            var candidates = category switch
            {
                "catalog" => ready.Where(file => database.CatalogFiles.Any(link => link.FileId == file.FileId)),
                "attachments" => ready.Where(file => database.MessageAttachments.Any(link =>
                    link.FileId == file.FileId && database.Messages.Any(message =>
                        message.Id == link.MessageId && !message.IsDeleted && message.Kind != MessageKind.Voice))),
                "voice" => ready.Where(file => database.MessageAttachments.Any(link =>
                    link.FileId == file.FileId && database.Messages.Any(message =>
                        message.Id == link.MessageId && !message.IsDeleted && message.Kind == MessageKind.Voice))),
                "emojis" => ready.Where(file => database.ServerEmojis.Any(emoji =>
                    emoji.FileId == file.FileId && emoji.DeletedAt == null)),
                "previews" => ready.Where(file => !file.PreviewUsesOriginal && file.PreviewStorageKey != null &&
                                                  file.PreviewStorageKey != ""),
                _ => ready.Where(file => !database.CatalogFiles.Any(link => link.FileId == file.FileId) &&
                                        !database.MessageAttachments.Any(link => link.FileId == file.FileId &&
                                            database.Messages.Any(message => message.Id == link.MessageId &&
                                                !message.IsDeleted)) &&
                                        !database.ServerEmojis.Any(emoji =>
                                            emoji.FileId == file.FileId && emoji.DeletedAt == null))
            };
            var retained = database.ChangeTracker.Entries().Select(entry => entry.Entity)
                .ToHashSet(ReferenceEqualityComparer.Instance);
            var ids = await candidates.Select(file => file.FileId).ToArrayAsync(ct);
            for (var offset = 0; offset < ids.Length; offset += BatchSize)
            {
                if (offset > 0)
                {
                    // Keep one transaction, but release the previous batch before tracking the next one.
                    await database.SaveChannelChangesAsync(ct);
                    ReleaseBatch(retained);
                }

                var batch = ids[offset..Math.Min(offset + BatchSize, ids.Length)];
                switch (category)
                {
                    case "previews":
                        {
                            var objects = await database.FileObjects.Where(file => batch.Contains(file.FileId))
                                .ToListAsync(ct);
                            foreach (var file in objects)
                            {
                                if (file.PreviewStorageKey is not { } key || file.PreviewUsesOriginal) continue;
                                previewKeys.Add(key);
                                file.MarkPreviewUnavailable(file.PreviewVersion);
                            }

                            continue;
                        }
                    case "catalog":
                        {
                            var publications = await database.CatalogFiles.Where(file => batch.Contains(file.FileId))
                                .ToListAsync(ct);
                            await protection.RequireAllAsync(actorId,
                                (Guid[])[.. publications.Select(file => file.PublishedByUserId).Distinct()], true, ct);
                            database.CatalogFiles.RemoveRange(publications);
                            break;
                        }
                    case "emojis":
                        {
                            var emojis = await database.ServerEmojis
                                .Where(emoji =>
                                    emoji.FileId != null && batch.Contains(emoji.FileId.Value) && emoji.DeletedAt == null)
                                .ToArrayAsync(ct);
                            await protection.RequireAllAsync(actorId,
                                (Guid[])[.. emojis.Select(emoji => emoji.AddedBy).Distinct()],
                                true, ct);
                            foreach (var emoji in emojis)
                            {
                                await ServerEmojiRemoval.ApplyAsync(database, emoji, emoji.Version, now, ct);
                                SqliteAuditWriter.Append(database, actorId, "ServerEmojiDeleted", emoji.Id);
                            }
                            break;
                        }
                    default:
                        await RemoveAttachmentsAsync(actorId, batch, category, now, protection, ct, retained: retained);
                        break;
                }

                // Flush references within this transaction before deciding whether the original can be reclaimed.
                await database.SaveChannelChangesAsync(ct);
                var unused = await FileObjectReferences.Unreferenced(database, now)
                    .Where(file => batch.Contains(file.FileId)).ToArrayAsync(ct);
                foreach (var file in unused)
                {
                    file.MarkDeleting(now);
                    fileIds.Add(file.FileId);
                }
            }
        }

        database.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), actorId, "Admin.StorageCleared", null, now, category));
        await database.SaveChannelChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new StorageCleanupPlan(fileIds, previewKeys, (string[])[.. profileKeys.Distinct(StringComparer.Ordinal)]);
    }

    public void DeleteProfileMedia(string key)
    {
        avatars.Delete(key);
    }

    /// <summary>Removes a departing profile's file references inside the caller's locked removal transaction.</summary>
    internal async Task<IReadOnlyList<Guid>> RemoveProfileFilesAsync(Guid userId, DateTimeOffset now,
        CancellationToken ct, bool preserveOtherAuthorsContent = false)
    {
        var owned = database.FileObjects.Where(file => file.UploadedByUserId == userId).Select(file => file.FileId);
        var fileIds = await owned
            .Union(from attachment in database.MessageAttachments
                   join message in database.Messages on attachment.MessageId equals message.Id
                   where message.AuthorId == userId
                   select attachment.FileId)
            .Union(database.CatalogFiles.Where(file => file.PublishedByUserId == userId).Select(file => file.FileId))
            .Union(database.ServerEmojis
                .Where(emoji => emoji.DeletedAt == null && emoji.FileId != null &&
                                (emoji.AddedBy == userId || !preserveOtherAuthorsContent &&
                                    owned.Contains(emoji.FileId.Value)))
                .Select(emoji => emoji.FileId!.Value))
            .ToArrayAsync(ct);

        foreach (var upload in await database.FileUploads.Where(upload => upload.UserId == userId &&
                                                                          (upload.State == FileUploadState.Active ||
                                                                           upload.State == FileUploadState.Completing))
                     .ToArrayAsync(ct)) upload.Cancel(now);
        await database.SaveChannelChangesAsync(ct);

        var cleanup = new List<Guid>();
        foreach (var batch in fileIds.Chunk(128))
        {
            database.CatalogFiles.RemoveRange(await database.CatalogFiles.Where(file =>
                    batch.Contains(file.FileId) && (file.PublishedByUserId == userId ||
                        !preserveOtherAuthorsContent && owned.Contains(file.FileId)))
                .ToArrayAsync(ct));
            foreach (var emoji in await database.ServerEmojis.Where(emoji =>
                             emoji.FileId != null && batch.Contains(emoji.FileId.Value) &&
                             emoji.DeletedAt == null &&
                             (emoji.AddedBy == userId || !preserveOtherAuthorsContent &&
                              owned.Contains(emoji.FileId.Value)))
                         .ToArrayAsync(ct))
                await ServerEmojiRemoval.ApplyAsync(database, emoji, emoji.Version, now, ct);

            await RemoveAttachmentsAsync(userId, batch, "profile", now, null, ct,
                preserveOtherAuthorsContent);
            await database.SaveChannelChangesAsync(ct);
            var unused = await FileObjectReferences.Unreferenced(database, now)
                .Where(file => batch.Contains(file.FileId))
                .ToArrayAsync(ct);
            foreach (var file in unused)
            {
                file.MarkDeleting(now);
                cleanup.Add(file.FileId);
            }
        }

        await database.SaveChannelChangesAsync(ct);
        return cleanup;
    }

    /// <summary>Releases the completed page without detaching entities owned by the calling operation.</summary>
    private void ReleaseBatch(IReadOnlySet<object> retained)
    {
        if (retained.Count == 0)
        {
            database.ChangeTracker.Clear();
            return;
        }

        foreach (var entry in database.ChangeTracker.Entries().Where(entry => !retained.Contains(entry.Entity)).ToArray())
            entry.State = EntityState.Detached;
    }

    private async Task RemoveAttachmentsAsync(Guid actorId, Guid[] ids, string category, DateTimeOffset now,
        AdministrationProtection? protection, CancellationToken ct, bool preserveOtherAuthorsContent = false,
        IReadOnlySet<object>? retained = null)
    {
        var query = from attachment in database.MessageAttachments
                    join message in database.Messages on attachment.MessageId equals message.Id
                    where ids.Contains(attachment.FileId)
                    where category == "profile" ? message.AuthorId == actorId ||
                                                  !preserveOtherAuthorsContent &&
                                                  database.FileObjects.Any(file =>
                                                      file.FileId == attachment.FileId && file.UploadedByUserId == actorId) :
                        category == "unpublished" ? message.IsDeleted :
                        category == "voice" ? message.Kind == MessageKind.Voice : message.Kind != MessageKind.Voice
                    select new { Attachment = attachment, Message = message };

        // Many messages may refer to a single catalog original. Collect the lock and permission
        // keys up front, then load all matching attachments of each message in the same page.
        var targets = await query.Select(row => new
        {
            row.Message.Id,
            row.Message.ChannelId,
            row.Message.AuthorId,
            row.Message.IsDeleted
        })
            .Distinct().ToArrayAsync(ct);
        var channels = await ForumMessageAccess.LoadCleanupChannelsAsync(database,
            [.. targets.Where(x => !x.IsDeleted).Select(x => x.ChannelId).Distinct()], ct);
        if (protection is not null)
            await protection.RequireAllAsync(actorId,
                (Guid[])[.. targets.Where(x => !x.IsDeleted).Select(x => x.AuthorId).Distinct()], true, ct);

        var deletion = new SqliteMessageDeletionEffects(database);
        var firstPage = true;
        foreach (var page in targets.Chunk(BatchSize))
        {
            if (!firstPage && retained is not null)
            {
                // Profile removal manages its own changes. Channel locks span the mutation transaction.
                await database.SaveChannelChangesAsync(ct);
                ReleaseBatch(retained);
                foreach (var scope in page.Where(x => !x.IsDeleted).Select(x => x.ChannelId).Distinct())
                {
                    var channel = channels[scope];
                    database.Channels.Attach(channel);
                    if (channel is { Type: ChannelType.ForumPost, ParentId: { } parent })
                        database.Channels.Attach(channels[parent]);
                }
            }

            firstPage = false;
            var pageIds = page.Select(x => x.Id).ToArray();
            var rows = await query.Where(row => pageIds.Contains(row.Message.Id)).ToArrayAsync(ct);
            database.MessageAttachments.RemoveRange(rows.Select(row => row.Attachment));
            await database.SaveChannelChangesAsync(ct);
            await PublicBotAttachmentReferences.RemoveDetachedAsync(database, rows.Select(row => row.Message), ct);

            var batch = rows.Select(row => row.Message).Where(x => !x.IsDeleted).DistinctBy(x => x.Id).ToArray();
            if (batch.Length == 0) continue;
            var batchIds = batch.Select(message => message.Id).ToArray();
            var remaining = (await database.MessageAttachments.AsNoTracking()
                .Where(attachment => batchIds.Contains(attachment.MessageId))
                .Select(attachment => attachment.MessageId).Distinct().ToArrayAsync(ct)).ToHashSet();
            foreach (var message in batch) message.ClearStoredAttachments(remaining.Contains(message.Id), now);
            await database.SaveChannelChangesAsync(ct);
            // Durable snapshots exclude reply previews, reactions and polls, so no recipient-specific
            // reads are needed. Project each bounded group once after its attachment revisions are saved.
            var projections = await new SqliteTextMessageProjection(database, clock).ProjectAsync(batch, null, ct);
            for (var index = 0; index < batch.Length; index++)
            {
                var message = batch[index];
                var channel = channels[message.ChannelId];
                // Keep pin invalidation, message event, parent-forum event and receipt redaction
                // in their original per-message order inside the caller's mutation transaction.
                if (message.IsDeleted)
                    await deletion.RemoveRelationsAsync(channel, message.Id, now, false,
                        false, ct);
                var projection = projections[index];
                var payload = JsonSerializer.Serialize(SqliteTextMessageProjection.Snapshot(projection));
                deletion.AppendEvent(channel, message.Id,
                    message.IsDeleted ? ChannelEventType.MessageDeleted : ChannelEventType.MessageEdited, now, payload);
                if (channel is { Type: ChannelType.ForumPost, ParentId: { } parentId })
                    ForumMessageAccess.Append(database, channels[parentId], channel.Id,
                        message.IsDeleted ? projection : null, now);
                if (message.IsDeleted)
                    await deletion.RedactReceiptsAsync(message.Id, payload, ct);
            }
        }
    }
}
