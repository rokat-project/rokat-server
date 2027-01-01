namespace Rokat.Application.Operations;

/// <summary>Supplies initial live settings and the immutable startup capacities they may not exceed.</summary>
public sealed record ServerRuntimeSettingsDefaults(
    int VoiceRoomCapacity = 16,
    int MaximumVoiceRooms = 128,
    int MaximumVoicePeers = 512,
    int MaximumActiveForumTopics = 1000,
    string DefaultBotTimeZone = "UTC");
