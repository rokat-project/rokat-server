using Rokat.Domain.Media;

namespace Rokat.Application.Media;

public sealed record MediaSessionAccess(
    Guid SessionId,
    Guid UserId,
    Guid AuthSessionId,
    Guid ChannelId,
    string RoomId,
    string Identity,
    string RoomName,
    long PasswordVersion,
    MediaPublishSources Sources,
    MediaPublishSources AllowedSources = MediaPublishSources.None,
    int MicrophoneBitrateKbps = 64,
    ServerMediaQualityDto? QualityPolicy = null,
    ScreenShareQualityDto? AuthorizedScreenShareQuality = null,
    string? ScreenShareStopReason = null,
    bool CanSubscribe = true,
    Guid? BotInstallationId = null,
    MediaPublishSources ReceiveSources = MediaPublishSources.Microphone | MediaPublishSources.Camera |
                                         MediaPublishSources.Screen | MediaPublishSources.ScreenAudio);

public sealed record MediaSessionDeviceInfo(Guid SessionId, Guid ChannelId, string ChannelName,
    Guid DeviceId, string DeviceName);

public sealed record MediaSessionStatus(
    Guid SessionId,
    Guid ChannelId,
    string? RoomId,
    MediaSessionState State,
    bool IsCurrent,
    string? RevocationReason = null,
    bool CanReauthorize = false,
    int MicrophoneBitrateKbps = 64,
    ServerMediaQualityDto? QualityPolicy = null,
    ScreenShareQualityDto? AuthorizedScreenShareQuality = null,
    string? ScreenShareStopReason = null,
    AfkPlacementDto? AfkPlacement = null,
    Guid? MovedToChannelId = null,
    string? MovedToChannelName = null);

public sealed record MediaPublishedTrack(
    string Sid,
    MediaPublishSources Source,
    bool? Muted = false,
    int Width = 0,
    int Height = 0);

public sealed record MediaParticipantSnapshot(
    string Identity,
    IReadOnlyList<MediaPublishedTrack> Tracks,
    string? Sid = null);

public sealed record MediaRoomInventory(IReadOnlySet<string> RoomNames, bool IsComplete);

public sealed record MediaSignalingAccess(MediaSessionAccess Access, CancellationToken Revoked);

public sealed record MediaSignalingPermit(
    Guid UserId,
    Guid AuthSessionId,
    CancellationToken Revoked,
    string Identity = "",
    string RoomName = "",
    bool IsBot = false,
    MediaSessionAccess? Access = null);
