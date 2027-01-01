using Microsoft.EntityFrameworkCore;
using Rokat.Application.Security;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Security;

/// <summary>Orders profile and session database locks so authenticated writes and revocation share one commit boundary.</summary>
internal static class SessionMutationAccess
{
    /// <summary>Serializes ban and kick receipt writers through a dedicated row that other mutations never acquire.</summary>
    public static async Task LockBanCommandsAsync(RokatDbContext database, CancellationToken ct)
    {
        if (database.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Ban command serialization requires a write transaction.");
        var affected = await database.BanCommandLocks.Where(row => row.Id == 1)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Version, row => row.Version + 1), ct);
        if (affected != 1) throw new InvalidOperationException("The ban command serialization row is missing.");
    }

    public static async Task LockAsync(RokatDbContext database, Guid userId, Guid sessionId, CancellationToken ct,
        Guid? otherUserId = null)
    {
        if (database.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Session mutation access requires a write transaction.");
        await LockUsersAsync(database, otherUserId is { } other ? [userId, other] : [userId], ct);
        await UpdateSessionLockAsync(database, userId, sessionId, ct);
    }

    public static async Task LockUsersAsync(RokatDbContext database, IEnumerable<Guid> userIds, CancellationToken ct)
    {
        foreach (var userId in userIds.Distinct().Order())
            await database.Users.Where(user => user.Id == userId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.LastSeenAt, user => user.LastSeenAt),
                    ct);
    }

    public static async Task LockSessionsAsync(RokatDbContext database,
        IEnumerable<(Guid UserId, Guid SessionId)> sessions, CancellationToken ct)
    {
        var rows = sessions.Distinct().OrderBy(session => session.UserId).ThenBy(session => session.SessionId)
            .ToArray();
        await LockUsersAsync(database, rows.Select(session => session.UserId), ct);
        await LockSessionRowsAsync(database, rows, ct);
    }

    public static async Task LockSessionRowsAsync(RokatDbContext database,
        IEnumerable<(Guid UserId, Guid SessionId)> sessions, CancellationToken ct)
    {
        if (database.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Session mutation access requires a write transaction.");
        var rows = sessions.Distinct().OrderBy(session => session.UserId).ThenBy(session => session.SessionId)
            .ToArray();
        foreach (var row in rows)
            await UpdateSessionLockAsync(database, row.UserId, row.SessionId, ct);
    }

    private static Task<int> UpdateSessionLockAsync(RokatDbContext database, Guid userId, Guid sessionId,
        CancellationToken ct)
    {
        return database.AuthSessions.Where(session => session.Id == sessionId && session.UserId == userId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.PasswordVersion,
                session => session.PasswordVersion), ct);
    }

    /// <summary>Locks the affected profiles once, then locks and validates the acting session.</summary>
    public static async Task<AuthSession> RequireAsync(RokatDbContext database, SessionPrincipal actor,
        TimeProvider clock, CancellationToken ct, Guid? otherUserId = null)
    {
        if (actor.IsBot || actor.UserId == Guid.Empty || actor.SessionId == Guid.Empty)
            throw new SessionRevokedException();
        await LockAsync(database, actor.UserId, actor.SessionId, ct, otherUserId);
        var session = await database.AuthSessions.AsNoTracking().SingleOrDefaultAsync(session =>
            session.Id == actor.SessionId && session.UserId == actor.UserId, ct);
        if (session is null || session.RevokedAt.HasValue) throw new SessionRevokedException();
        return !session.IsUsable(clock.GetUtcNow()) ? throw new SessionExpiredException() : session;
    }
}
