using Rokat.Application.Channels;

namespace Rokat.Server.Channels;

/// <summary>Converts persisted channel, message, role and event projections to HTTP and realtime contracts.</summary>
public static class ChannelContractMapper
{
    internal static ChannelVoiceUpdate? VoiceUpdate(UpdateChannelRequest request) =>
        request.VoiceSettings is { } voice ? new(voice.MaxParticipants, voice.MicrophoneBitrateKbps) : null;

    internal static IReadOnlyList<ChannelOverwriteUpdate>? OverwriteUpdates(UpdateChannelRequest request)
    {
        if (request.OverwriteChanges is not { } changes) return null;
        if (changes.Count == 0 || changes.Any(change => change is null))
            throw new TextChannelException(ApiErrorCodes.InvalidRequest, "Invalid channel access changes.");
        return changes.Select(change => new ChannelOverwriteUpdate(change.RoleId,
            (Domain.Channels.ChannelPermission)change.Allow, (Domain.Channels.ChannelPermission)change.Deny,
            change.ExpectedVersion)).ToArray();
    }

    internal static ChannelMutationResult UpdateResult(TextChannelRecord channel) =>
        new(ToManagedContract(channel))
        {
            UpdatedOverwrites = channel.UpdatedOverwrites?.Select(rule =>
                new ChannelRoleOverwriteDto(rule.ChannelId, rule.RoleId, (ChannelPermission)rule.Allow,
                    (ChannelPermission)rule.Deny, rule.Version)).ToArray()
        };

    internal static InitialVoiceSettings? InitialVoice(CreateChannelRequest request)
    {
        return request.InitialVoiceSettings is { } voice
            ? new InitialVoiceSettings(voice.MaxParticipants, voice.MicrophoneBitrateKbps)
            : null;
    }

    internal static IReadOnlyList<InitialChannelOverwrite>? InitialAccess(CreateChannelRequest request)
    {
        var rules = request.InitialOverwrites;
        if (rules is null) return null;
        if (request.RequestId == Guid.Empty || rules.Count == 0 || rules.Any(rule => rule is null))
            throw new TextChannelException(ApiErrorCodes.InvalidRequest, "Invalid initial channel access rules.");
        return rules.Select(rule => new InitialChannelOverwrite(rule.RoleId,
            (Domain.Channels.ChannelPermission)rule.Allow, (Domain.Channels.ChannelPermission)rule.Deny)).ToArray();
    }

    internal static ReactionMutationResult ToContract(StoredReactionMutationResult result)
    {
        return new ReactionMutationResult(result.MessageId,
            (ReactionSummaryDto[])[.. result.Reactions.Select(x => new ReactionSummaryDto(x.Emoji, x.Count, x.IsMine))], result.Added,
            result.ScopeSequence);
    }

    internal static MessageDto ToContract(TextMessageRecord message) => MessageContractMapper.ToContract(message);

    internal static ChannelEventDto ToContract(TextChannelEventRecord @event) => ToContract(@event, null);

    private static ChannelEventDto ToContract(TextChannelEventRecord @event, Guid? reader)
    {
        return new ChannelEventDto(
            @event.EventId, @event.ScopeId, @event.ScopeSequence,
            @event.Type switch
            {
                Domain.Channels.ChannelEventType.MessageCreated => ChannelEventType.MessageCreated,
                Domain.Channels.ChannelEventType.MessageEdited => ChannelEventType.MessageEdited,
                Domain.Channels.ChannelEventType.MessageDeleted => ChannelEventType.MessageDeleted,
                Domain.Channels.ChannelEventType.ChannelChanged => ChannelEventType.ChannelChanged,
                Domain.Channels.ChannelEventType.PermissionChanged => ChannelEventType.PermissionChanged,
                Domain.Channels.ChannelEventType.ReactionAdded => ChannelEventType.ReactionAdded,
                Domain.Channels.ChannelEventType.ReactionRemoved => ChannelEventType.ReactionRemoved,
                Domain.Channels.ChannelEventType.PollChanged => ChannelEventType.PollChanged,
                Domain.Channels.ChannelEventType.PinsChanged => ChannelEventType.PinsChanged,
                Domain.Channels.ChannelEventType.ForumChanged => ChannelEventType.ForumChanged,
                _ => throw new ArgumentOutOfRangeException(nameof(@event), @event.Type,
                    "Unsupported channel event type.")
            },
            @event.Message is null ? null : ToContract(@event.Message),
            @event.Channel is null ? null : ToContract(@event.Channel),
            @event.PermissionRevision,
            @event.Reaction is { } reaction
                ? new ReactionEventDto(reaction.MessageId, reaction.UserId, reaction.Emoji, reaction.Count)
                : null,
            @event.RelatedMessageId, @event.ForumPostId, @event.ForumPostDeleted)
        {
            ForumMessageMentions = reader is { } userId ? @event.ForumMessageMentions?.ForReader(userId) : null
        };
    }

    public static EventReplayResponse ToContract(TextEventReplayPage page) => ToContract(page, null);

    internal static EventReplayResponse ToContract(TextEventReplayPage page, Guid? reader)
    {
        return new EventReplayResponse(
            (ChannelEventDto[])[.. page.Events.Select(item => ToContract(item, reader))],
            page.HasMore, page.NextAfter, page.CurrentSequence);
    }

    internal static RoleDto ToContract(RoleRecord role)
    {
        return new RoleDto(role.Id, role.Name,
            (ChannelPermission)(long)role.Permissions, role.Version, role.Position, role.Color);
    }

    private static ManagedChannelDto ToContract(TextChannelEventChannelRecord channel)
    {
        return new ManagedChannelDto(
            channel.Id, channel.Name, ToContract(channel.Type),
            channel.CategoryId, channel.Position, channel.ArchivedAt is not null, channel.Version,
            channel.MaxParticipants, channel.MicrophoneBitrateKbps, channel.IsAfk, channel.IsTemporary,
            channel.TemporaryOwnerId, channel.IsAnnouncement, channel.IconKey);
    }

    internal static ChannelSummary ToContract(TextChannelRecord channel)
    {
        return new ChannelSummary(
            channel.Id, channel.Name, ToContract(channel.Type),
            channel.CategoryId, channel.Position, channel.ArchivedAt is not null, channel.Version, channel.CanRead,
            channel.CanSend,
            channel.MaxParticipants, channel.MicrophoneBitrateKbps, (ChannelPermission)channel.Permissions,
            IsAfk: channel.IsAfk, IsTemporary: channel.IsTemporary, TemporaryOwnerId: channel.TemporaryOwnerId,
            IsAnnouncement: channel.IsAnnouncement, IconKey: channel.IconKey,
            EveryonePermissions: channel.EveryonePermissions is { } everyonePermissions
                ? (ChannelPermission)(long)everyonePermissions
                : null);
    }

    internal static ManagedChannelDto ToManagedContract(TextChannelRecord channel)
    {
        return new ManagedChannelDto(
            channel.Id, channel.Name, ToContract(channel.Type),
            channel.CategoryId, channel.Position, channel.ArchivedAt is not null, channel.Version,
            channel.MaxParticipants, channel.MicrophoneBitrateKbps, channel.IsAfk, channel.IsTemporary,
            channel.TemporaryOwnerId, channel.IsAnnouncement, channel.IconKey);
    }

    /// <summary>Maps standalone channel types. Forum posts are created through their parent forum.</summary>
    internal static TextChannelKind? CreatableKind(ChannelType type) => type switch
    {
        ChannelType.Text => TextChannelKind.Text,
        ChannelType.Voice => TextChannelKind.Voice,
        ChannelType.Category => TextChannelKind.Category,
        ChannelType.Forum => TextChannelKind.Forum,
        _ => null
    };

    private static ChannelType ToContract(TextChannelKind type)
    {
        return type switch
        {
            TextChannelKind.Text => ChannelType.Text,
            TextChannelKind.Voice => ChannelType.Voice,
            TextChannelKind.Forum => ChannelType.Forum,
            TextChannelKind.ForumPost => ChannelType.ForumPost,
            _ => ChannelType.Category
        };
    }
}
