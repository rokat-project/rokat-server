using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Moderation;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Moderation;

/// <summary>Coalesces required timeout effects and removes terminal work with generation-safe acknowledgements.</summary>
public static class AutoModDeliveryQueue
{
    public static async Task EnqueueTimeoutAsync(RokatDbContext database, Guid userId, DateTimeOffset now,
        CancellationToken ct)
    {
        if (database.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Required effects must be recorded in their mutation transaction.");
        await SessionMutationAccess.LockUsersAsync(database, [userId], ct);
        var pending = database.AutoModDeliveries.Local.FirstOrDefault(x => x.PendingTimeoutUserId == userId);
        if (pending is not null && database.Entry(pending).State != EntityState.Added)
        {
            await database.Entry(pending).ReloadAsync(ct);
            if (pending.PendingTimeoutUserId != userId || database.Entry(pending).State == EntityState.Detached)
                pending = null;
        }

        pending ??= await database.AutoModDeliveries.SingleOrDefaultAsync(x => x.PendingTimeoutUserId == userId, ct);
        if (pending is null)
            database.AutoModDeliveries.Add(new AutoModDelivery(Guid.NewGuid(), userId, "Timeout", now));
        else pending.RequestTimeoutAgain(now);
    }

    public static async Task<int> ExpireNotificationsAsync(RokatDbContext database, DateTimeOffset now,
        CancellationToken ct)
    {
        await using var transaction = await database.BeginChannelMutationAsync(ct);
        var days = await database.ServerSettings.AsNoTracking().Select(x => (int?)x.ServiceRetentionDays)
            .SingleOrDefaultAsync(ct) ?? 1;
        var cutoff = DataRetentionPolicy.Cutoff(now, days);
        var stale = await database.AutoModDeliveries.Where(x => x.CompletedAt == null && x.Kind != "Timeout" &&
                                                                x.CreatedAt < cutoff)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Take(128).ToArrayAsync(ct);
        foreach (var notification in stale) notification.Expire(now);
        database.AutoModDeliveries.RemoveRange(stale);
        await database.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return stale.Length;
    }

    public static Task<bool> CompleteAsync(RokatDbContext database, Guid id, Guid userId, long generation,
        DateTimeOffset now, CancellationToken ct)
    {
        return UpdateAsync(database, id, userId, generation, now, true, ct);
    }

    public static Task<bool> DeferAsync(RokatDbContext database, Guid id, Guid userId, long generation,
        DateTimeOffset nextAttempt, CancellationToken ct)
    {
        return UpdateAsync(database, id, userId, generation,
            nextAttempt, false, ct);
    }

    private static async Task<bool> UpdateAsync(RokatDbContext database, Guid id, Guid userId, long generation,
        DateTimeOffset at, bool complete, CancellationToken ct)
    {
        await using var transaction = await database.BeginChannelMutationAsync(ct);
        // Producers lock this identity before reading its pending key. Completion cannot race a stale pending read.
        await SessionMutationAccess.LockUsersAsync(database, [userId], ct);
        var current = await database.AutoModDeliveries.SingleOrDefaultAsync(x => x.Id == id, ct);
        if (current is null)
        {
            await transaction.CommitAsync(ct);
            return false;
        }

        await database.Entry(current).ReloadAsync(ct);
        if (database.Entry(current).State == EntityState.Detached)
        {
            await transaction.CommitAsync(ct);
            return false;
        }

        var changed = complete ? current.CompleteExpected(generation, at) : current.DeferExpected(generation, at);
        if (changed)
        {
            // The durable decision stays in the moderation journal; an acknowledged queue item owns no history.
            if (complete) database.AutoModDeliveries.Remove(current);
            await database.SaveChangesAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return changed;
    }
}
