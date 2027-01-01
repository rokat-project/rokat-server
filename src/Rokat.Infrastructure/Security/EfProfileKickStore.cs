using Microsoft.EntityFrameworkCore;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Security;

/// <summary>Atomically revokes profile sessions and records an idempotent, administrator-attributed kick.</summary>
public sealed class EfProfileKickStore(RokatDbContext database) : IProfileKickStore
{
    public async Task<ProfileKickResult> KickAsync(ProfileKickCommand command, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        await SessionMutationAccess.LockBanCommandsAsync(database, cancellationToken);
        var actor = await database.AuthSessions.AsNoTracking()
            .SingleOrDefaultAsync(value => value.Id == command.ActorSessionId, cancellationToken);
        if (actor is null || !actor.IsUsable(now)) throw new SessionRevokedException();
        await SessionMutationAccess.LockUsersAsync(database, [actor.UserId, command.UserId], cancellationToken);
        await SessionMutationAccess.LockSessionRowsAsync(database,
            [(actor.UserId, command.ActorSessionId)], cancellationToken);
        actor = await database.AuthSessions.AsNoTracking().SingleOrDefaultAsync(
            value => value.Id == command.ActorSessionId && value.UserId == actor.UserId, cancellationToken);
        if (actor is null || !actor.IsUsable(now)) throw new SessionRevokedException();
        var permissions = await new SqliteChannelAuthorizationStore(database)
            .GetServerPermissionsAsync(actor.UserId, cancellationToken);
        if (!permissions.HasFlag(ChannelPermission.KickMembers))
            throw new ConnectionSecurityException("Member removal is not permitted.", "Forbidden");
        var auditActor = actor.UserId;
        const string action = "User.UserKicked";
        await new AdministrationProtection(database).RequireAsync(auditActor, command.UserId, ct: cancellationToken);
        var user = await database.Users.SingleOrDefaultAsync(value => value.Id == command.UserId, cancellationToken)
                   ?? throw new ArgumentException("The profile was not found.");
        var receipt = await database.ProfileKickReceipts.AsNoTracking()
            .SingleOrDefaultAsync(value => value.RequestId == command.RequestId, cancellationToken);
        if (receipt is not null && (receipt.ActorId != auditActor || receipt.UserId != command.UserId))
            throw new ConnectionSecurityException("The request id is already in use.", "Conflict");
        var sessions = await database.AuthSessions.Where(value => value.UserId == command.UserId &&
                                                                  (receipt == null
                                                                      ? value.RevokedAt == null
                                                                      : value.RevokedAt != null))
            .OrderBy(value => value.Id).ToListAsync(cancellationToken);
        if (receipt is null)
        {
            await SessionMutationAccess.LockSessionRowsAsync(database,
                sessions.Select(session => (session.UserId, session.Id)), cancellationToken);
            foreach (var session in sessions) session.Revoke(now);
            database.ProfileKickReceipts.Add(new ProfileKickReceipt(command.RequestId, auditActor, command.UserId,
                now));
            database.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), auditActor, action,
                command.UserId, now, user.DisplayName));
            await database.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new ProfileKickResult((Guid[])[.. sessions.Select(value => value.Id)], receipt is not null);
    }
}
