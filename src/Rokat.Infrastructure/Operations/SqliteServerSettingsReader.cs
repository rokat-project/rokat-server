using Microsoft.EntityFrameworkCore;
using Rokat.Application.Network;
using Rokat.Application.Operations;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Bots;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Operations;

/// <summary>Reads public server identity, decoration and member counts without exposing security settings or invisible activity.</summary>
public sealed class SqliteServerSettingsReader(RokatDbContext database, TimeProvider? timeProvider = null,
    Uri? publicAddress = null)
    : IServerSettingsReader
{
    public async Task<ServerDescription> ReadAsync(CancellationToken cancellationToken)
    {
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var cutoff = now - PresenceConstants.OnlineTimeToLive;
        // Match the member directory: retained authors without profile credentials are not server members.
        var members = database.Users.Where(user =>
            database.ProfileCredentials.Any(credential => credential.UserId == user.Id) ||
            (user.BotInstallationId != null && database.BotInstallations.Any(bot => bot.Id == user.BotInstallationId &&
                bot.State != Domain.Bots.BotInstallationState.Deleted)));
        var activeBots = BotPresenceQueries.ActiveInstallationIds(database, now);
        var server = await database.ServerSettings
            .AsNoTracking()
            .Where(settings => settings.Id == 1)
            .Select(ServerAppearanceProjection.Compose((settings, appearance) => new ServerDescription(
                settings.InstanceId, settings.Name,
                settings.BootstrapPasswordHash != null || settings.ServerPasswordHash != null,
                appearance,
                new ServerMediaQualityDto((ScreenSharePreset)settings.MaximumScreenSharePreset,
                    settings.MaximumMicrophoneBitrateKbps, settings.MediaQualityVersion),
                members.Count(user => user.BotInstallationId != null
                    ? activeBots.Contains(user.BotInstallationId.Value)
                    : user.PresencePreference != PresencePreference.Invisible &&
                      user.LastSeenAt > cutoff && user.LastSeenAt <= now),
                members.Count(), !settings.SetupCompleted, null)))
            .SingleAsync(cancellationToken);
        if (server.SetupRequired) return server;
        var network = await database.NetworkSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (network is null) return server;
        var visibility = NetworkOptionsPolicy.VisibilityWithoutPassword(network.Enabled && !server.PasswordRequired,
            network.Recommendations, network.Publication, publicAddress);
        return server with
        {
            Network = new NetworkCapabilitiesDto(network.Enabled, network is { Enabled: true, Profiles: true },
                !ApplicationAddressPolicy.LanDebugEnabled && network is { Enabled: true, Recommendations: true }, visibility.Publication &&
                network.Categories.Length != 0 && network.Description.Length != 0 && network.Language.Length != 0,
                visibility.Recommendations, network.RetentionDays)
        };
    }
}
