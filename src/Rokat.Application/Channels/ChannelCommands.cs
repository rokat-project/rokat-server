namespace Rokat.Application.Channels;

public sealed record CreateChannelCommand(
    Guid RequestId,
    Guid ActorId,
    string Name,
    TextChannelKind Type,
    Guid? ParentId,
    int Position,
    Guid? AdministrationSessionId = null,
    string? IconKey = null,
    IReadOnlyList<InitialChannelOverwrite>? InitialOverwrites = null,
    InitialVoiceSettings? InitialVoiceSettings = null);

/// <summary>Sets capacity and microphone quality in the channel creation transaction.</summary>
public sealed record InitialVoiceSettings(int? MaxParticipants, int MicrophoneBitrateKbps);

public sealed record InitialChannelOverwrite(Guid RoleId, ChannelPermission Allow, ChannelPermission Deny);

public sealed record UpdateChannelCommand(
    Guid ActorId,
    Guid ChannelId,
    string Name,
    Guid? ParentId,
    int Position,
    long ExpectedVersion,
    Guid? AdministrationSessionId = null,
    bool IconSpecified = false,
    string? IconKey = null,
    ChannelVoiceUpdate? VoiceSettings = null,
    IReadOnlyList<ChannelOverwriteUpdate>? OverwriteChanges = null,
    Security.SessionPrincipal? Profile = null);

public sealed record ChannelVoiceUpdate(int? MaxParticipants, int MicrophoneBitrateKbps);

public sealed record ChannelOverwriteUpdate(Guid RoleId, ChannelPermission Allow, ChannelPermission Deny,
    long ExpectedVersion);
