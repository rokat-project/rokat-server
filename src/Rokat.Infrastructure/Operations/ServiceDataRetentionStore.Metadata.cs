using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Moderation;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Operations;

/// <summary>Reclaims completed security and decoration history without discarding active restrictions or version guards.</summary>
public sealed partial class ServiceDataRetentionStore
{
    private async Task<int> PurgeCompletedModerationAsync(DateTimeOffset now, DateTimeOffset serviceCutoff,
        DateTimeOffset logCutoff, RetentionReferences references, CancellationToken ct)
    {
        var removed = await PurgeBanHistoryAsync(logCutoff, references, ct);

        var restrictions = database.MediaRestrictions.Where(x =>
                (x.RevokedAt < serviceCutoff || x.ExpiresAt < serviceCutoff) &&
                !database.MediaCommandReceipts.Any(r => r.RestrictionId == x.Id));
        var restrictionIds = await UnreferencedAsync(restrictions.OrderBy(x => x.RevokedAt ?? x.ExpiresAt)
            .ThenBy(x => x.Id).Select(x => x.Id), references, ReferenceKind.Restriction, ct);
        if (restrictionIds.Length > 0)
            removed += await restrictions.Where(x => restrictionIds.Contains(x.Id)).ExecuteDeleteAsync(ct);

        var timeoutIds = await UnreferencedAsync(database.MemberTimeouts.Where(x =>
                (x.EndedAt ?? x.ExpiresAt) < serviceCutoff &&
                !database.AutoModDeliveries.Any(d => d.UserId == x.UserId && d.CompletedAt == null))
            .OrderBy(x => x.EndedAt ?? x.ExpiresAt).ThenBy(x => x.UserId).Select(x => x.UserId),
            references, ReferenceKind.Timeout, ct);
        await SessionMutationAccess.LockUsersAsync(database, timeoutIds, ct);
        var timeouts = await database.MemberTimeouts.Where(x => timeoutIds.Contains(x.UserId))
            .ToArrayAsync(ct);
        removed += ForgetCompletedTimeouts(timeouts, now, serviceCutoff);
        await database.SaveChangesAsync(ct);
        return removed;
    }

    private static int ForgetCompletedTimeouts(ReadOnlySpan<MemberTimeout> timeouts, DateTimeOffset now,
        DateTimeOffset cutoff)
    {
        var cleared = 0;
        foreach (var timeout in timeouts)
        {
            // A timeout may have been extended between the candidate query and the user lock.
            if (timeout.IsActive(now)) continue;
            if (timeout.ForgetCompletedDetails(cutoff)) cleared++;
        }

        return cleared;
    }

    private async Task<int> PurgeBanHistoryAsync(DateTimeOffset cutoff, RetentionReferences references, CancellationToken ct)
    {
        var bans = database.BanRules.Where(x =>
            (x.RevokedAt < cutoff || x.ExpiresAt < cutoff) &&
            !database.BanCommandReceipts.Any(r => r.BanId == x.Id));
        var ids = await UnreferencedAsync(bans.OrderBy(x => x.RevokedAt ?? x.ExpiresAt).ThenBy(x => x.Id)
            .Select(x => x.Id), references, ReferenceKind.Ban, ct);
        if (ids.Length == 0) return 0;

        // IncludeAllDevices can give one ban unbounded fingerprint/IP history. Drain every level before its parent.
        var fingerprints = database.BanFingerprints.Where(x => ids.Contains(x.BanRuleId));
        var removed = await DeleteBatchAsync(database.HwidComponents.Where(x =>
            fingerprints.Any(f => f.Id == x.BanFingerprintId)).OrderBy(x => x.Id), x => x.Id, ct);
        removed += await DeleteBatchAsync(fingerprints.Where(x =>
            !database.HwidComponents.Any(h => h.BanFingerprintId == x.Id)).OrderBy(x => x.Id), x => x.Id, ct);
        removed += await bans.Where(x => ids.Contains(x.Id) &&
                                         !database.BanFingerprints.Any(f => f.BanRuleId == x.Id))
            .ExecuteDeleteAsync(ct);
        return removed;
    }

    private async Task<int> PurgeExpiredConnectionLinksAsync(DateTimeOffset serviceCutoff,
        DateTimeOffset logCutoff, CancellationToken ct)
    {
        var links = database.ConnectionLinks.Where(x =>
            (x.RevokedAt < logCutoff || x.ExpiresAt < logCutoff) && x.CreatedAt < serviceCutoff);
        var ids = await links.OrderBy(x => x.RevokedAt ?? x.ExpiresAt).Select(x => x.Id).Take(BatchSize)
            .ToArrayAsync(ct);
        if (ids.Length == 0) return 0;

        // A popular link can own millions of uses: drain bounded keys instead of cascading its entire history.
        var uses = await database.ConnectionLinkUses.Where(x => ids.Contains(x.LinkId))
            .OrderBy(x => x.LinkId).ThenBy(x => x.UserId).Select(x => new { x.LinkId, x.UserId })
            .Take(BatchSize).ToArrayAsync(ct);
        var removed = 0;
        foreach (var group in uses.GroupBy(x => x.LinkId))
        {
            var userIds = group.Select(x => x.UserId).ToArray();
            removed += await database.ConnectionLinkUses.Where(x => x.LinkId == group.Key && userIds.Contains(x.UserId))
                .ExecuteDeleteAsync(ct);
        }

        removed += await links.Where(x => ids.Contains(x.Id) &&
                                          !database.ConnectionLinkUses.Any(u => u.LinkId == x.Id))
            .ExecuteDeleteAsync(ct);
        return removed;
    }

    private async Task<int> PurgeDeviceHistoryAsync(DateTimeOffset now, DateTimeOffset cutoff,
        RetentionReferences references, CancellationToken ct)
    {
        var devices = RetirableDevices(now, cutoff);
        var ids = await UnreferencedAsync(devices.OrderBy(x => x.LastSeenAt).ThenBy(x => x.Id).Select(x => x.Id),
            references, ReferenceKind.Device, ct);
        return ids.Length == 0 ? 0 : await devices.Where(x => ids.Contains(x.Id)).ExecuteDeleteAsync(ct);
    }

    private IQueryable<ProfileDevice> RetirableDevices(DateTimeOffset now, DateTimeOffset cutoff) =>
        database.ProfileDevices.Where(x => x.LastSeenAt < cutoff &&
                                                                   // Preserve the latest known machine of a live profile, even if it is currently offline.
                                                                   (!database.Users.Any(u =>
                                                                        u.Id == x.UserId && !u.IsAnonymized) ||
                                                                    database.ProfileDevices
                                                                        .Where(d => d.UserId == x.UserId)
                                                                        .OrderByDescending(d => d.LastSeenAt)
                                                                        .ThenByDescending(d => d.Id).Select(d => d.Id)
                                                                        .First() != x.Id) &&
                                                                   !database.SessionFingerprints.Any(s =>
                                                                       s.ProfileDeviceId == x.Id &&
                                                                       database.AuthSessions.Any(a =>
                                                                           a.Id == s.AuthSessionId &&
                                                                           a.RevokedAt == null &&
                                                                           a.AccessExpiresAt > now)) &&
                                                                   !database.BanFingerprints.Any(b =>
                                                                       b.ProfileDeviceId == x.Id &&
                                                                       database.BanRules.Any(r => r.Id == b.BanRuleId &&
                                                                           r.RevokedAt == null &&
                                                                           (r.ExpiresAt == null ||
                                                                            r.ExpiresAt > now))));

    private async Task<int> PurgeDeletedEmojisAsync(DateTimeOffset cutoff, RetentionReferences references,
        CancellationToken ct)
    {
        var candidates = database.ServerEmojis.Where(x => x.DeletedAt < cutoff &&
            !database.AuditEntries.Any(a => a.TargetId == x.Id));
        var ids = await UnreferencedAsync(candidates.OrderBy(x => x.DeletedAt).ThenBy(x => x.Id).Select(x => x.Id),
            references, ReferenceKind.Emoji, ct);
        return ids.Length == 0 ? 0 : await candidates.Where(x => ids.Contains(x.Id)).ExecuteDeleteAsync(ct);
    }
}
