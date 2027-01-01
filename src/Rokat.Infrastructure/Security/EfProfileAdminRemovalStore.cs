using System.Data;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Files;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Files;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Security;

/// <summary>Retires a member profile and its active personal state atomically while retaining shared history.</summary>
public sealed class EfProfileAdminRemovalStore(
    RokatDbContext database,
    AvatarFileStorage avatars,
    TimeProvider clock) : IProfileAdminRemovalStore
{
    public async Task<ProfileAdminRemovalResult> RemoveAsync(ProfileAdminRemovalCommand command, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        using var previewLease = await FilePreviewGate.EnterAsync(cancellationToken);
        IReadOnlyList<Guid> sessions;
        string? avatarKey = null;
        string? bannerKey = null;
        var removed = false;
        using (await FileReferenceGate.EnterAsync(cancellationToken))
        {
            await using var transaction = await database.BeginChannelMutationAsync(cancellationToken,
                IsolationLevel.Serializable);
            await database.ServerSettings.Where(settings => settings.Id == 1)
                .ExecuteUpdateAsync(setters => setters.SetProperty(settings => settings.Name,
                    settings => settings.Name), cancellationToken);
            var actorIdentity = await database.AuthSessions.AsNoTracking()
                .SingleOrDefaultAsync(value => value.Id == command.ActorSessionId, cancellationToken)
                ?? throw new SessionRevokedException();
            await SessionMutationAccess.LockUsersAsync(database, [actorIdentity.UserId, command.UserId],
                cancellationToken);
            var actorId = await AdministrationStoreAccess.RequireAsync(database, command.ActorSessionId,
                ChannelPermission.RemoveMembers, clock, cancellationToken);

            if (actorId == command.UserId)
                throw new ConnectionSecurityException("Members cannot remove their own profile through moderation.",
                    "Forbidden");
            await new AdministrationProtection(database).RequireAsync(actorId, command.UserId,
                ct: cancellationToken);
            var user = await database.Users.SingleOrDefaultAsync(value => value.Id == command.UserId,
                            cancellationToken)
                       ?? throw new ArgumentException("The profile was not found.");
            if (user.BotInstallationId is not null || user.IncomingWebhookId is not null)
                throw new ConnectionSecurityException("Integrations are managed separately.", "Forbidden");

            var credential = await database.ProfileCredentials.SingleOrDefaultAsync(
                value => value.UserId == command.UserId, cancellationToken);
            if (user.IsAnonymized || credential is null)
            {
                if (!user.IsAnonymized)
                    throw new ArgumentException("The profile credentials were not found.");
                sessions = await database.AuthSessions.AsNoTracking()
                    .Where(value => value.UserId == command.UserId && value.RevokedAt != null)
                    .OrderBy(value => value.Id).Select(value => value.Id).ToArrayAsync(cancellationToken);
                await transaction.CommitAsync(CancellationToken.None);
            }
            else
            {
                var allSessions = await database.AuthSessions.Where(value => value.UserId == command.UserId)
                    .OrderBy(value => value.Id).ToListAsync(cancellationToken);
                await SessionMutationAccess.LockSessionRowsAsync(database,
                    allSessions.Select(value => (value.UserId, value.Id)), cancellationToken);
                foreach (var session in allSessions) session.Revoke(now);
                sessions = (Guid[])[.. allSessions.Select(value => value.Id)];

                avatarKey = user.AvatarStorageKey;
                bannerKey = user.BannerStorageKey;
                database.ProfileCredentials.Remove(credential);
                database.UserRoles.RemoveRange(await database.UserRoles
                    .Where(value => value.UserId == command.UserId).ToArrayAsync(cancellationToken));
                database.MediaRestrictions.RemoveRange(await database.MediaRestrictions
                    .Where(value => value.UserId == command.UserId).ToArrayAsync(cancellationToken));
                database.MemberTimeouts.RemoveRange(await database.MemberTimeouts
                    .Where(value => value.UserId == command.UserId).ToArrayAsync(cancellationToken));
                database.AutoModDeliveries.RemoveRange(await database.AutoModDeliveries
                    .Where(value => value.PendingTimeoutUserId == command.UserId).ToArrayAsync(cancellationToken));
                database.BotSelectedFileGrants.RemoveRange(await database.BotSelectedFileGrants
                    .Where(value => value.UserId == command.UserId).ToArrayAsync(cancellationToken));
                database.DirectMessageInboxes.RemoveRange(await database.DirectMessageInboxes
                    .Where(value => value.UserId == command.UserId).ToArrayAsync(cancellationToken));
                database.DirectMessageOneTimePreKeys.RemoveRange(await database.DirectMessageOneTimePreKeys
                    .Where(value => value.UserId == command.UserId)
                    .ToArrayAsync(cancellationToken));
                database.DirectMessageBlocks.RemoveRange(await database.DirectMessageBlocks
                    .Where(value => value.OwnerUserId == command.UserId || value.BlockedUserId == command.UserId)
                    .ToArrayAsync(cancellationToken));
                await database.DirectMessageEnvelopes
                    .Where(value => value.SenderUserId == command.UserId || value.RecipientUserId == command.UserId ||
                                    value.ConversationUserId == command.UserId)
                    .ExecuteDeleteAsync(cancellationToken);
                database.DirectMessagePreKeyClaims.RemoveRange(await database.DirectMessagePreKeyClaims
                    .Where(value => value.OwnerUserId == command.UserId || value.RequesterUserId == command.UserId)
                    .ToArrayAsync(cancellationToken));

                _ = await new EfStorageCleanupStore(database, avatars, clock)
                    .RemoveProfileFilesAsync(command.UserId, now, cancellationToken,
                        preserveOtherAuthorsContent: true);
                await new Network.NetworkStore(database).RemoveUserDataAsync(user.Id, cancellationToken);
                user.ForgetProfile();
                database.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), actorId, "User.ProfileRemoved",
                    command.UserId, now));
                await database.SaveChannelChangesAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                await transaction.CommitAsync(CancellationToken.None);
                removed = true;
            }
        }

        return new ProfileAdminRemovalResult(sessions, avatarKey, bannerKey, removed);
    }
}
