using Microsoft.EntityFrameworkCore;
using Rokat.Application.Security;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Security;

/// <summary>Rechecks current administrative capabilities inside configuration write transactions.</summary>
public static class AdministrationStoreAccess
{
    /// <summary>Serializes configuration mutations before taking profile, session or channel locks.</summary>
    internal static Task<int> LockSettingsAsync(RokatDbContext database, CancellationToken cancellationToken)
    {
        return database.ServerSettings.Where(settings => settings.Id == 1)
            .ExecuteUpdateAsync(setters => setters.SetProperty(settings => settings.Name, settings => settings.Name),
                cancellationToken);
    }

    public static async Task<Guid> RequireAsync(RokatDbContext database, Guid sessionId, ChannelPermission permission,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        // Configuration changes lock the singleton before Users -> AuthSessions, matching password changes.
        await LockSettingsAsync(database, cancellationToken);
        var identity = await database.AuthSessions.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == sessionId, cancellationToken);
        if (identity is null) throw new SessionRevokedException();
        var profile = await SessionMutationAccess.RequireAsync(database,
            new SessionPrincipal(identity.UserId, identity.Id, identity.PasswordVersion), clock, cancellationToken);
        var version = await database.ServerSettings.AsNoTracking().Select(x => x.PasswordVersion)
            .SingleAsync(cancellationToken);
        if (profile.PasswordVersion != version)
            throw new SessionRevokedException();

        var permissions = await new SqliteChannelAuthorizationStore(database)
            .GetServerPermissionsAsync(profile.UserId, cancellationToken);
        return !permissions.HasFlag(ChannelPermission.OpenAdminPanel | permission)
            ? throw new ConnectionSecurityException("The administrator operation is not permitted.", "Forbidden")
            : profile.UserId;
    }
}
