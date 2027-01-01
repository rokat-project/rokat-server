using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Media;

/// <summary>Checks current profile sessions before resolving media and administration permissions.</summary>
internal sealed class MediaActorAuthorization(RokatDbContext database, TimeProvider clock)
{
    public async Task<ChannelPermission> GetPermissionsAsync(SessionPrincipal? user,
        AdministrationPrincipal? administrator,
        Guid channelId, CancellationToken cancellationToken, string? machineAction = null)
    {
        var now = clock.GetUtcNow();
        var userId = administrator?.UserId ?? user?.UserId ?? throw new SessionRevokedException();
        var sessionId = administrator?.SessionId ?? user!.SessionId;
        if (user is { IsBot: true })
        {
            if (administrator is not null) throw new MediaAccessException("Forbidden");
            await Bots.BotResourceAccess.RequireAsync(database, BotPrincipal.FromSession(user),
                machineAction is null
                    ? BotPermissions.VoiceRead
                    : BotPermissions.VoiceModerate,
                channelId, machineAction, clock, cancellationToken);
            var current =
                await new SqliteChannelAuthorizationStore(database).GetEffectiveAsync(userId, channelId,
                    cancellationToken);
            return !current.Has(ChannelPermission.ViewChannel)
                ? throw new MediaAccessException("Forbidden")
                : current.Permissions;
        }

        var session = await database.AuthSessions.AsNoTracking()
            .SingleOrDefaultAsync(value => value.Id == sessionId && value.UserId == userId, cancellationToken);
        if (session is null || !session.IsUsable(now)) throw new SessionRevokedException();

        var authorization = new SqliteChannelAuthorizationStore(database);
        var batch = await authorization.GetEffectiveBatchAsync([userId], [channelId], cancellationToken);
        if (administrator is not null &&
            (batch.GetServerPermissions(userId) & ChannelPermission.OpenAdminPanel) == 0)
            throw new MediaAccessException("Forbidden");
        var permissions = batch.GetEffective(userId, channelId);
        return !permissions.Has(ChannelPermission.ViewChannel)
            ? throw new MediaAccessException("Forbidden")
            : permissions.Permissions;
    }
}
