using Rokat.Application.Media;
using Rokat.Application.Operations;
using Rokat.Infrastructure.Media;
using Rokat.Server.Configuration;
using Rokat.Server.Media.Sfu;
using Rokat.Server.Realtime;

namespace Rokat.Server.Hosting;

/// <summary>Registers media admission, room control and voice state reconciliation.</summary>
internal static class ServerMediaServices
{
    internal static void AddRokatMedia(this IServiceCollection services, RokatOptions settings,
        SfuGatewayOptions sfuGateway, SfuIceServers sfuIce)
    {
        services.AddSingleton(settings.Media);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IMediaSessionTokenIssuer, MediaTokenService>();
        services.AddSingleton(sfuIce);
        services.AddSingleton(sfuGateway);
        services.AddSingleton<SfuRoomRegistry>();
        services.AddSingleton<IMediaRoomControl, SfuRoomControl>();
        services.AddSingleton<MediaRuntimeState>();
        services.AddSingleton<BotMediaRevocationQueue>();
        services.AddScoped<IMediaSessionStore, RuntimeMediaSessionStore>();
        services.AddScoped<IMemberVoiceMover, RuntimeMediaSessionStore>();
        services.AddScoped<IAfkStore, RuntimeMediaSessionStore>();
        services.AddScoped<AfkService>();
        services.AddScoped<IMediaSignalingAdmissionStore, RuntimeMediaSessionStore>();
        services.AddScoped<IBotMediaAdmissionGuard, RuntimeMediaSessionStore>();
        services.AddHostedService<Bots.BotMediaAdmissionWorker>();
        services.AddHostedService<Bots.BotMediaRevocationWorker>();
        services.AddScoped<MediaSignalingAuthorization>();
        services.AddScoped<SfuSignalingGateway>();
        services.AddScoped<MediaSessionService>();
        services.AddScoped<SqliteVoiceModerationStore>();
        services.AddScoped<IVoiceModerationStore>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteVoiceModerationStore>());
        services.AddScoped<IMemberModerationPresenceReader>(serviceProvider =>
            serviceProvider.GetRequiredService<SqliteVoiceModerationStore>());
        services.AddScoped<VoiceModerationService>();
        services.AddScoped<VoicePresenceAudience>();
        services.AddScoped<VoicePresencePublisher>();
        services.AddHostedService<VoicePresenceWorker>();
        services.AddScoped<IVoiceChannelSettingsStore, SqliteVoiceChannelSettingsStore>();
        services.AddScoped<IAdminRuntimeSettingsStore, Rokat.Infrastructure.Operations.SqliteAdminRuntimeSettingsStore>();
        services.AddScoped<VoiceChannelSettingsService>();
        services.AddScoped<IServerMediaQualityStore, SqliteServerMediaQualityStore>();
        services.AddScoped<ServerMediaQualityService>();
        services.AddScoped<MediaRuntimeReconciler>();
        services.AddHostedService<MediaRuntimeWorker>();
    }
}
