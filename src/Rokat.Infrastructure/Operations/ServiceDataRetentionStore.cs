using System.Data;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Files;
using Rokat.Domain.Files;
using Rokat.Domain.Operations;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Operations;

/// <summary>Retires bounded batches of completed service history while preserving replay, references and live security state.</summary>
public sealed partial class ServiceDataRetentionStore(
    RokatDbContext database,
    NewsActivityCleanupCursor? newsActivityCleanupCursor = null)
{
    private const int BatchSize = 128;
    private const int NewsScanLimit = BatchSize * 8;

    private readonly NewsActivityCleanupCursor _newsActivityCleanupCursor =
        newsActivityCleanupCursor ?? new NewsActivityCleanupCursor();

    public async Task<int> PurgeAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        using var fileLease = await FileReferenceGate.EnterAsync(ct);
        await using var transaction = await database.BeginChannelMutationAsync(ct, IsolationLevel.Serializable);
        var settings = await database.ServerSettings.AsNoTracking().SingleOrDefaultAsync(ct);
        var serviceCutoff = DataRetentionPolicy.Cutoff(now, settings?.ServiceRetentionDays ?? 1);
        var logCutoff = DataRetentionPolicy.Cutoff(now, settings?.LogRetentionDays ?? 30);
        var deviceCutoff = DataRetentionPolicy.Cutoff(now, settings?.DeviceHistoryRetentionDays ?? 90);

        var removed = await PurgeReceiptsAsync(serviceCutoff, ct);
        removed += await DeleteBatchAsync(database.AuditEntries.Where(x => x.CreatedAt < logCutoff)
            .OrderBy(x => x.CreatedAt), x => x.Id, ct);
        removed += await DeleteBatchAsync(database.AutoModEvents.Where(x => x.CreatedAt < logCutoff &&
                                                                            !database.AutoModDeliveries.Any(d =>
                                                                                d.EventId == x.Id &&
                                                                                d.CompletedAt == null))
            .OrderBy(x => x.CreatedAt), x => x.Id, ct);
        // Transport cleanup is durable and independent: locked bytes keep their cleanup row until a later pass.
        var selectedUploads = database.BotSelectedFileGrants.Where(grant => grant.ExpiresAt > now)
            .Select(grant => grant.UploadId);
        removed += await DeleteBatchAsync(database.FileUploads.Where(x =>
                (x.State == FileUploadState.Completed || x.State == FileUploadState.Cancelled ||
                 x.State == FileUploadState.Expired) && x.TerminalAt < serviceCutoff && x.TransportDeletedAt != null &&
                !selectedUploads.Contains(x.UploadId) &&
                !database.CatalogPublicationReceipts.Any(r => r.UploadId == x.UploadId))
            .OrderBy(x => x.TerminalAt), x => x.UploadId, ct);

        var references = await ReadReferencesAsync(now, serviceCutoff, logCutoff, deviceCutoff, ct);
        removed += await PurgeCompletedModerationAsync(now, serviceCutoff, logCutoff, references, ct);
        removed += await PurgeExpiredConnectionLinksAsync(serviceCutoff, logCutoff, ct);
        removed += await PurgeDeviceHistoryAsync(now, deviceCutoff, references, ct);

        removed += await PurgeDeletedFilesAsync(references, ct);
        removed += await PurgeDeletedEmojisAsync(serviceCutoff, references, ct);
        var newsCleanup = await PurgeNewsActivitiesAsync(ct);
        removed += newsCleanup.Removed;
        removed += await DeleteBatchAsync(database.Messages.Where(x => x.IsDeleted && x.EditedAt < serviceCutoff &&
                                                                       !database.Messages.Any(reply =>
                                                                           reply.ReplyToMessageId == x.Id) &&
                                                                       !database.EventLog.Any(e =>
                                                                           e.MessageId == x.Id) &&
                                                                       !database.MessageCommandReceipts.Any(r =>
                                                                           r.MessageId == x.Id) &&
                                                                       !database.ReactionCommandReceipts.Any(r =>
                                                                           r.MessageId == x.Id) &&
                                                                       !database.ChatFeatureReceipts.Any(r =>
                                                                           r.MessageId == x.Id) &&
                                                                       !database.MessageAttachments.Any(a =>
                                                                           a.MessageId == x.Id) &&
                                                                       !database.MessageReactions.Any(r =>
                                                                           r.MessageId == x.Id) &&
                                                                       !database.MessagePins.Any(p =>
                                                                           p.MessageId == x.Id) &&
                                                                       !database.MessagePolls.Any(p =>
                                                                           p.MessageId == x.Id) &&
                                                                       !database.ForumPosts.Any(p =>
                                                                           p.FirstMessageId == x.Id) &&
                                                                       !database.AutoModEvents.Any(e =>
                                                                           e.MessageId == x.Id))
            .OrderBy(x => x.EditedAt), x => x.Id, ct);

        // Recheck all references after locking the identity in the same transaction as its physical deletion.
        var users = await UnreferencedAsync(RetirableProfiles().OrderBy(x => x.Id).Select(x => x.Id),
            references, ReferenceKind.User, ct);
        await SessionMutationAccess.LockUsersAsync(database, users, ct);
        if (users.Length > 0)
        {
            // A cleared timeout retains only a version for a living identity, never an identity of its own.
            await database.MemberTimeouts.Where(x => users.Contains(x.UserId) && x.ExpiresAt == null &&
                                                     x.Reason == null && x.Source == null && x.EndedAt == null)
                .ExecuteDeleteAsync(ct);
            removed += await RetirableProfiles().Where(x => users.Contains(x.Id)).ExecuteDeleteAsync(ct);
        }

        await transaction.CommitAsync(ct);
        _newsActivityCleanupCursor.Commit(newsCleanup.Cursor, newsCleanup.Ceiling);
        return removed;
    }

    private async Task<(int Removed, long Cursor, long? Ceiling)> PurgeNewsActivitiesAsync(CancellationToken ct)
    {
        var (cursor, activeCeiling) = _newsActivityCleanupCursor.Read();
        var ceiling = activeCeiling ?? await database.NewsActivities.AsNoTracking()
            .Select(activity => (long?)activity.Id).MaxAsync(ct) ?? 0;
        // Scan by primary key, including live rows, so a live prefix cannot delay cleanup.
        // Stop the cursor at the last examined row when the deletion budget is exhausted.
        var rows = await database.NewsActivities.AsNoTracking()
            .Where(activity => activity.Id > cursor && activity.Id <= ceiling)
            .OrderBy(activity => activity.Id)
            .Select(activity => new
            {
                activity.Id,
                Orphan = !database.Messages.Any(message => message.Id == activity.MessageId && !message.IsDeleted) ||
                         !database.NewsChannelSettings.Any(setting => setting.ChannelId == activity.ChannelId &&
                             setting.SelectionId == activity.SelectionId)
            })
            .Take(NewsScanLimit).ToArrayAsync(ct);
        if (rows.Length == 0)
            return (0, 0, null);

        var ids = new List<long>(BatchSize);
        var examined = 0;
        foreach (var row in rows)
        {
            examined++;
            if (row.Orphan) ids.Add(row.Id);
            if (ids.Count == BatchSize) break;
        }

        var last = rows[examined - 1].Id;
        var finished = examined == rows.Length && (rows.Length < NewsScanLimit || last >= ceiling);
        if (ids.Count == 0) return (0, finished ? 0 : last, finished ? null : ceiling);
        var removed = await database.NewsActivities.Where(activity => ids.Contains(activity.Id) &&
                (!database.Messages.Any(message => message.Id == activity.MessageId && !message.IsDeleted) ||
                 !database.NewsChannelSettings.Any(setting => setting.ChannelId == activity.ChannelId &&
                     setting.SelectionId == activity.SelectionId)))
            .ExecuteDeleteAsync(ct);
        return (removed, finished ? 0 : last, finished ? null : ceiling);
    }

    private async Task<int> PurgeReceiptsAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        var removed = await DeleteActorReceiptsAsync(database.MessageCommandReceipts.Where(x => x.CreatedAt < cutoff)
            .OrderBy(x => x.CreatedAt), ct);
        removed += await DeleteActorReceiptsAsync(database.ReactionCommandReceipts.Where(x => x.CreatedAt < cutoff)
            .OrderBy(x => x.CreatedAt), ct);
        removed += await DeleteActorReceiptsAsync(database.ChatFeatureReceipts.Where(x => x.CreatedAt < cutoff)
            .OrderBy(x => x.CreatedAt), ct);
        removed += await DeleteActorReceiptsAsync(database.ForumCommandReceipts.Where(x => x.CreatedAt < cutoff)
            .OrderBy(x => x.CreatedAt), ct);
        removed += await DeleteActorReceiptsAsync(database.MediaCommandReceipts.Where(x => x.CreatedAt < cutoff)
            .OrderBy(x => x.CreatedAt), ct);
        removed += await DeleteActorReceiptsAsync(database.AutoModReceipts.Where(x => x.CreatedAt < cutoff)
            .OrderBy(x => x.CreatedAt), ct);
        removed += await DeleteBatchAsync(database.BanCommandReceipts.Where(x => x.CreatedAt < cutoff)
            .OrderBy(x => x.CreatedAt), x => x.Id, ct);
        removed += await DeleteBatchAsync(database.CatalogPublicationReceipts.Where(x => x.PublishedAt < cutoff)
            .OrderBy(x => x.PublishedAt), x => x.RequestId, ct);
        removed += await DeleteBatchAsync(database.ProfileKickReceipts.Where(x => x.CreatedAt < cutoff)
            .OrderBy(x => x.CreatedAt), x => x.RequestId, ct);
        return removed;
    }

    private async Task<int> PurgeDeletedFilesAsync(RetentionReferences references, CancellationToken ct)
    {
        var files = RetirableFiles();
        var ids = await UnreferencedAsync(files.OrderBy(x => x.DeletedAt).ThenBy(x => x.FileId)
            .Select(x => x.FileId), references, ReferenceKind.File, ct);
        if (ids.Length == 0) return 0;
        // Removed emoji retain a readable name for old markup, without retaining deleted physical-object metadata.
        await database.ServerEmojis.Where(x => x.DeletedAt != null && x.FileId != null && ids.Contains(x.FileId.Value))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.FileId, (Guid?)null), ct);
        return await files.Where(x => ids.Contains(x.FileId)).ExecuteDeleteAsync(ct);
    }

    private IQueryable<FileObject> RetirableFiles() =>
        database.FileObjects.Where(x => x.State == FileObjectState.Deleted &&
                                                    !database.CatalogFiles.Any(c => c.FileId == x.FileId) &&
                                                    !database.MessageAttachments.Any(a => a.FileId == x.FileId) &&
                                                    !database.FileUploads.Any(u => u.FileId == x.FileId) &&
                                                    !database.CatalogPublicationReceipts.Any(r =>
                                                        r.FileId == x.FileId) &&
                                                    !database.ServerEmojis.Any(e =>
                                                        e.FileId == x.FileId && e.DeletedAt == null));

    private IQueryable<User> RetirableProfiles()
    {
        return database.Users.Where(x => x.IsAnonymized &&
                                         !database.ServerSettings.Any(s =>
                                             s.CreatorUserId == x.Id) &&
                                         !database.ProfileCredentials.Any(c =>
                                             c.UserId == x.Id) &&
                                         !database.AuthSessions.Any(s =>
                                             s.UserId == x.Id) &&
                                         !database.UserRoles.Any(r =>
                                             r.UserId == x.Id) &&
                                         !database.Messages.Any(m =>
                                             m.AuthorId == x.Id) &&
                                         !database.MessageReactions.Any(r =>
                                             r.UserId == x.Id) &&
                                         !database.PollBallots.Any(b =>
                                             b.UserId == x.Id) &&
                                         !database.MessagePins.Any(p =>
                                             p.PinnedByUserId == x.Id) &&
                                         !database.ForumPosts.Any(p =>
                                             p.AuthorId == x.Id) &&
                                         !database.Channels.Any(c =>
                                             c.TemporaryOwnerId == x.Id) &&
                                         !database.MediaRestrictions.Any(r =>
                                             r.UserId == x.Id) &&
                                         !database.BanFingerprints.Any(b =>
                                             b.UserId == x.Id) &&
                                         !database.ProfileDevices.Any(d =>
                                             d.UserId == x.Id) &&
                                         !database.SessionFingerprints.Any(s =>
                                             s.UserId == x.Id) &&
                                         !database.FileUploads.Any(u =>
                                             u.UserId == x.Id) &&
                                         !database.FileObjects.Any(f =>
                                             f.UploadedByUserId == x.Id) &&
                                         !database.FileFolders.Any(f =>
                                             f.OwnerUserId == x.Id) &&
                                         !database.CatalogFiles.Any(f =>
                                             f.PublishedByUserId == x.Id) &&
                                         !database.CatalogPublicationReceipts
                                             .Any(r => r.PublishedByUserId ==
                                                       x.Id) &&
                                         !database.ServerEmojis.Any(e =>
                                             e.AddedBy == x.Id) &&
                                         !database.MessageCommandReceipts.Any(r =>
                                             r.ActorId == x.Id) &&
                                         !database.ReactionCommandReceipts.Any(r =>
                                             r.ActorId == x.Id) &&
                                         !database.ChatFeatureReceipts.Any(r =>
                                             r.ActorId == x.Id) &&
                                         !database.ForumCommandReceipts.Any(r =>
                                             r.ActorId == x.Id) &&
                                         !database.MediaCommandReceipts.Any(r =>
                                             r.ActorId == x.Id) &&
                                         !database.ProfileKickReceipts.Any(r =>
                                             r.ActorId == x.Id ||
                                             r.UserId == x.Id) &&
                                         !database.AuditEntries.Any(a =>
                                             a.ActorId == x.Id ||
                                             a.TargetId == x.Id) &&
                                         !database.AutoModEvents.Any(e =>
                                             e.UserId == x.Id) &&
                                         !database.AutoModReceipts.Any(r =>
                                             r.ActorId == x.Id) &&
                                         !database.AutoModDeliveries.Any(d =>
                                             d.UserId == x.Id) &&
                                         !database.AutoModRules.Any(r =>
                                             r.CreatedBy == x.Id ||
                                             r.ConfiguredBy == x.Id) &&
                                         !database.MemberTimeouts.Any(t =>
                                             t.UserId == x.Id &&
                                             (t.ExpiresAt != null ||
                                              t.Reason != null ||
                                              t.Source != null ||
                                              t.EndedAt != null)) &&
                                         !database.ConnectionLinkUses.Any(u =>
                                             u.UserId == x.Id));
    }

    // Read only bounded keys, never large cached command results. Materialized keys also avoid provider-specific DELETE LIMIT.
    private static async Task<int> DeleteBatchAsync<T, TKey>(IQueryable<T> candidates,
        Expression<Func<T, TKey>> identity, CancellationToken ct) where T : class
    {
        var ids = await candidates.Select(identity).Take(BatchSize).ToArrayAsync(ct);
        if (ids.Length == 0) return 0;
        var contains = Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [typeof(TKey)],
            Expression.Constant(ids), identity.Body);
        return await candidates.Where(Expression.Lambda<Func<T, bool>>(contains, identity.Parameters))
            .ExecuteDeleteAsync(ct);
    }

    private static async Task<int> DeleteActorReceiptsAsync<T>(IQueryable<T> candidates, CancellationToken ct)
        where T : class
    {
        var keys = await candidates.Select(x => new
        {
            ActorId = EF.Property<Guid>(x, "ActorId"),
            RequestId = EF.Property<Guid>(x, "RequestId")
        }).Take(BatchSize).ToArrayAsync(ct);
        if (keys.Length == 0) return 0;
        var parameter = Expression.Parameter(typeof(T), "receipt");
        var actor = Expression.Call(typeof(EF), nameof(EF.Property), [typeof(Guid)], parameter,
            Expression.Constant("ActorId"));
        var request = Expression.Call(typeof(EF), nameof(EF.Property), [typeof(Guid)], parameter,
            Expression.Constant("RequestId"));
        Expression none = Expression.Constant(false);
        var predicate = keys.Aggregate(none, (matches, key) =>
            Expression.OrElse(matches, Expression.AndAlso(
                Expression.Equal(actor, Expression.Constant(key.ActorId)),
                Expression.Equal(request, Expression.Constant(key.RequestId)))));
        return await candidates.Where(Expression.Lambda<Func<T, bool>>(predicate, parameter)).ExecuteDeleteAsync(ct);
    }
}
