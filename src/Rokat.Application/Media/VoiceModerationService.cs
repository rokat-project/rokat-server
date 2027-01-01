using Rokat.Application.Channels;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Domain.Media;

namespace Rokat.Application.Media;

public enum VoiceModerationAction
{
    Exclude,
    RestrictPublishing,
    LiftRestriction
}

public enum VoiceReentryMode
{
    None,
    Temporary,
    UntilRevoked
}

public sealed record VoiceModerationCommand(
    Guid RequestId,
    Guid ChannelId,
    Guid UserId,
    VoiceModerationAction Action,
    VoiceReentryMode ReentryMode = VoiceReentryMode.None,
    DateTimeOffset? ExpiresAt = null,
    MediaPublishSources Sources = MediaPublishSources.None,
    string? Reason = null,
    Guid? RestrictionId = null,
    long? ExpectedVersion = null,
    Guid? TargetAdmissionId = null);

public sealed record VoiceRestrictionSnapshot(
    Guid Id,
    Guid UserId,
    Guid ChannelId,
    bool DenyJoin,
    MediaPublishSources DeniedSources,
    DateTimeOffset? ExpiresAt,
    string? Reason,
    long Version,
    string? DisplayName = null);

public sealed record VoiceParticipantSnapshot(
    Guid UserId,
    string DisplayName,
    Guid SessionId,
    string Identity,
    long AvatarVersion = 0,
    string MicState = "unknown",
    IReadOnlyList<string>? PublishedSources = null,
    bool IsDeafened = false,
    string? WatchingScreenIdentity = null,
    bool IsBot = false,
    IReadOnlyList<string>? ReceiveSources = null,
    string MediaAccessState = "Active",
    Guid? BotInstallationId = null);

public sealed record VoiceChannelSnapshot(
    Guid ChannelId,
    string? RoomId,
    string State,
    ChannelPermission Permissions,
    IReadOnlyList<VoiceParticipantSnapshot> Participants,
    IReadOnlyList<VoiceRestrictionSnapshot> Restrictions,
    int ActiveCount = 0,
    int? MaxParticipants = null,
    int MicrophoneBitrateKbps = 64,
    int EffectiveMicrophoneBitrateKbps = 64,
    int MaximumMicrophoneBitrateKbps = 256,
    Guid Epoch = default,
    long Revision = 0);

/// <summary>Identifies a visible channel's last committed public presence version.</summary>
public sealed record VoicePresenceRevision(Guid ChannelId, Guid Epoch, long Revision);

public sealed record VoicePresenceObservation(VoiceChannelSnapshot Snapshot, DateTimeOffset? RefreshAt);

/// <summary>Persists room moderation and current permitted presence through narrow media operations.</summary>
public interface IVoiceModerationStore
{
    Task<VoiceChannelSnapshot> GetStateAsync(SessionPrincipal? user, AdministrationPrincipal? owner, Guid channelId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<VoiceChannelSnapshot>> GetPresenceAsync(SessionPrincipal user,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<VoicePresenceRevision>> GetPresenceRevisionsAsync(SessionPrincipal user,
        CancellationToken cancellationToken = default);

    /// <summary>Reads selected trusted snapshots and their next time-based membership boundary; null selects all voice channels.</summary>
    Task<IReadOnlyList<VoicePresenceObservation>> GetPresenceObservationsForPublisherAsync(
        IReadOnlyCollection<Guid>? channelIds, CancellationToken cancellationToken = default);

    Task<VoiceRestrictionSnapshot?> ModerateAsync(SessionPrincipal? user, AdministrationPrincipal? owner,
        VoiceModerationCommand command, CancellationToken cancellationToken = default);

    Task SetMemberMicrophoneAsync(SessionPrincipal? user, AdministrationPrincipal? owner, Guid userId,
        MemberMicrophoneRequest request, CancellationToken cancellationToken = default);

}

/// <summary>Pairs the moderation request's fresh authorization snapshot with its matching voice presence.</summary>
public sealed record VoiceModerationPresenceContext(
    IReadOnlyList<Channel> Channels,
    ChannelPermissionBatch Authorization,
    IReadOnlyList<VoiceChannelSnapshot> Presence);

/// <summary>Reads voice presence and permissions together for a member moderation request.</summary>
public interface IMemberModerationPresenceReader
{
    /// <summary>Checks the current session, then reads one fresh authorization batch and the matching voice presence.</summary>
    Task<VoiceModerationPresenceContext> ReadAsync(SessionPrincipal user, Guid targetUserId,
        CancellationToken cancellationToken = default);
}

/// <summary>Authenticates separate user and owner credentials before applying room-scoped voice actions.</summary>
public sealed class VoiceModerationService(
    SessionService sessions,
    AdministrationService administration,
    IVoiceModerationStore store)
{
    /// <summary>Uses the current request's authenticated identity while retaining the store's live permission checks.</summary>
    public Task<VoiceChannelSnapshot> GetStateAsync(SessionPrincipal principal, Guid channelId,
        CancellationToken ct = default)
    {
        return store.GetStateAsync(principal, null, channelId, ct);
    }

    public async Task<IReadOnlyList<VoiceChannelSnapshot>> GetPresenceAsync(string token,
        CancellationToken ct = default)
    {
        return await store.GetPresenceAsync(await sessions.AuthenticateAccessAsync(token, cancellationToken: ct), ct);
    }

    public async Task<IReadOnlyList<VoicePresenceRevision>> GetPresenceRevisionsAsync(string token,
        CancellationToken ct = default)
    {
        return await store.GetPresenceRevisionsAsync(await sessions.AuthenticateAccessAsync(token, cancellationToken: ct), ct);
    }

    public async Task<VoiceRestrictionSnapshot?> ModerateAsync(string token, VoiceModerationCommand command,
        CancellationToken ct = default)
    {
        return await store.ModerateAsync(await sessions.AuthenticateAccessAsync(token, cancellationToken: ct), null, command, ct);
    }

    public async Task<VoiceChannelSnapshot> GetOwnerStateAsync(string token, Guid channelId,
        CancellationToken ct = default)
    {
        var principal = await administration.AuthenticateSectionAsync(token, "voiceState", cancellationToken: ct);
        return await store.GetStateAsync(null, principal, channelId, ct);
    }

    public async Task<VoiceRestrictionSnapshot?> ModerateAsOwnerAsync(string token, VoiceModerationCommand command,
        CancellationToken ct = default)
    {
        var principal = await administration.AuthenticateSectionAsync(token, "members", cancellationToken: ct);
        return await store.ModerateAsync(null, principal, command, ct);
    }
}
