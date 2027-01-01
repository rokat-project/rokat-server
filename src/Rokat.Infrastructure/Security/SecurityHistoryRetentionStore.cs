using Microsoft.EntityFrameworkCore;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Security;

/// <summary>Deletes expired or revoked sessions in bounded transactions after a retention window.</summary>
public sealed class SecurityHistoryRetentionStore(RokatDbContext database)
{
    public const int MaximumBatchSize = 128;
    private static TimeSpan RetentionPeriod { get; } = TimeSpan.FromDays(1);

    public async Task<int> PurgeAsync(DateTimeOffset now, int batchSize = MaximumBatchSize,
        CancellationToken cancellationToken = default)
    {
        if (batchSize <= 0) return 0;
        batchSize = Math.Min(batchSize, MaximumBatchSize);
        now = now.ToUniversalTime();
        var cutoff = now <= DateTimeOffset.MinValue.Add(RetentionPeriod)
            ? DateTimeOffset.MinValue
            : now.Subtract(RetentionPeriod);

        // Separate expiry/revocation indexes keep discovery bounded even with a large historical backlog.
        var expired = await database.AuthSessions.AsNoTracking().TagWith("SecurityRetentionExpiredSessions")
            .Where(session => session.AccessExpiresAt <= cutoff)
            .OrderBy(session => session.AccessExpiresAt).ThenBy(session => session.Id)
            .Select(session => session.Id).Take(batchSize).ToArrayAsync(cancellationToken);
        var revoked = await database.AuthSessions.AsNoTracking().Where(session => session.RevokedAt <= cutoff)
            .OrderBy(session => session.RevokedAt).ThenBy(session => session.Id)
            .Select(session => session.Id).Take(batchSize).ToArrayAsync(cancellationToken);
        var sessionIds = expired.Concat(revoked).Distinct().Take(batchSize).ToArray();
        if (sessionIds.Length == 0) return 0;

        using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var closedSessions = database.AuthSessions.Where(session => Enumerable.Contains(sessionIds, session.Id) &&
                                                                    (session.RevokedAt <= cutoff ||
                                                                     session.AccessExpiresAt <= cutoff));
        var rows = await database.AuthSessions.AsNoTracking()
            .Where(session => Enumerable.Contains(sessionIds, session.Id))
            .Select(session => new { session.UserId, session.Id }).ToArrayAsync(cancellationToken);
        await SessionMutationAccess.LockSessionsAsync(database, rows.Select(row => (row.UserId, row.Id)),
            cancellationToken);
        // A session must still qualify after the session locks have been acquired.
        var removed = await closedSessions.ExecuteDeleteAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return removed;
    }
}
