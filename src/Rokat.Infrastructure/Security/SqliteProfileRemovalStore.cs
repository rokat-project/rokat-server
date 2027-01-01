using System.Data;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Security;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Security;

/// <summary>Atomically erases profile credentials and metadata, revokes every session and preserves anonymous history references.</summary>
public sealed class SqliteProfileRemovalStore(
    RokatDbContext database,
    ITokenDigest digest,
    AvatarFileStorage avatars,
    TimeProvider clock) : IProfileRemovalStore
{
    public async Task RemoveAsync(Guid instanceId, string selector, string verifier,
        CancellationToken cancellationToken = default)
    {
        using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var transaction =
            await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var settings = await database.ServerSettings.AsNoTracking().SingleAsync(cancellationToken);
        if (settings.InstanceId != instanceId)
            throw new ConnectionSecurityException("The server instance has changed.", "InvalidInstance");
        var credential =
            await database.ProfileCredentials.SingleOrDefaultAsync(x => x.Selector == selector, cancellationToken);
        // A lost acknowledgement can be retried after credentials have already been removed.
        if (credential is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        if (!digest.VerifyPersistent(verifier, credential.VerifierHash)) throw new InvalidProfileCredentialException();
        if (settings.CreatorUserId == credential.UserId)
            throw new ConnectionSecurityException(
                "The creator profile requires explicit offline ownership recovery before removal.", "Forbidden");

        await SessionMutationAccess.LockUsersAsync(database, [credential.UserId], cancellationToken);

        var user = await database.Users.SingleAsync(x => x.Id == credential.UserId, cancellationToken);
        var avatarKey = user.AvatarStorageKey;
        var bannerKey = user.BannerStorageKey;
        var now = clock.GetUtcNow();
        foreach (var session in await database.AuthSessions.Where(x => x.UserId == user.Id)
                     .ToArrayAsync(cancellationToken))
            session.Revoke(now);
        database.ProfileCredentials.Remove(credential);
        database.UserRoles.RemoveRange(await database.UserRoles.Where(x => x.UserId == user.Id)
            .ToArrayAsync(cancellationToken));
        await new Network.NetworkStore(database).RemoveUserDataAsync(user.Id, cancellationToken);
        user.ForgetProfile();
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (avatarKey is not null) avatars.DeleteAfterCommit(avatarKey);
        if (bannerKey is not null) avatars.DeleteAfterCommit(bannerKey);
    }
}
