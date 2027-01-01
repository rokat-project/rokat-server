namespace Rokat.Application.Operations;

public sealed record ServerDescription(
    Guid InstanceId,
    string Name,
    bool PasswordRequired,
    ServerAppearanceRecord? Appearance = null,
    ServerMediaQualityDto? MediaQuality = null,
    int OnlineCount = 0,
    int MemberCount = 0,
    bool SetupRequired = false,
    NetworkCapabilitiesDto? Network = null,
    int VoiceRoomCapacity = 16,
    int MaximumVoiceParticipantsPerRoom = 16,
    bool IncomingWebhooksEnabled = false);
