using Rokat.Application.Operations;

namespace Rokat.Server.Security;

/// <summary>Builds the same public decoration and media summary for discovery, bootstrap and live updates.</summary>
internal static class PublicServerInfo
{
    public static string? BannerUrl(ServerAppearanceRecord? appearance)
    {
        return appearance is { HasBanner: true }
            ? $"{ProtocolConstants.ServerBannerPath}?v={appearance.Version}"
            : null;
    }

    public static string? CoverUrl(ServerAppearanceRecord? appearance)
    {
        return appearance is { HasCover: true }
            ? $"{ProtocolConstants.ServerCoverPath}?v={appearance.Version}"
            : null;
    }

    public static ServerInfoResponse Create(ServerDescription info, bool mediaEnabled)
    {
        if (info.SetupRequired)
            return new ServerInfoResponse(info.InstanceId, string.Empty, ProtocolConstants.ApiVersion,
                info.PasswordRequired, [], SetupRequired: true);

        return new ServerInfoResponse(
            info.InstanceId, info.Name, ProtocolConstants.ApiVersion, info.PasswordRequired,
            mediaEnabled
                ? ["voice", "camera", "screen_share", "screen_share_audio", "bots"]
                : ["bots"],
            info.Appearance?.Description,
            OnlineCount: info.OnlineCount, MemberCount: info.MemberCount,
            Version: System.Reflection.CustomAttributeExtensions
                .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(
                    typeof(ServerInfoService).Assembly)?.InformationalVersion.Split('+')[0],
            Rules: info.Appearance?.Rules, BannerUrl: BannerUrl(info.Appearance), MediaQuality: info.MediaQuality,
            CoverUrl: CoverUrl(info.Appearance), CoverCrop: info.Appearance?.CoverCrop,
            CoverColor: info.Appearance?.CoverColor,
            IconUrl: info.Appearance is { HasBanner: true }
                ? $"{ProtocolConstants.ServerIconPath}?v={info.Appearance.Version}"
                : null,
            BotSchemaVersion: BotFeatures.SchemaVersion,
            BotFeatures: BotFeatures.All, BotLimits: new BotLimitsDto(), BotApiVersions: BotApiVersions.Supported,
            Network: info.Network, VoiceRoomCapacity: info.VoiceRoomCapacity,
            MaximumVoiceParticipantsPerRoom: info.MaximumVoiceParticipantsPerRoom,
            IncomingWebhooksEnabled: info.IncomingWebhooksEnabled);
    }
}
