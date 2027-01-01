using Rokat.Application.Channels;
using Rokat.Domain.Channels;

namespace Rokat.Infrastructure.Channels;

/// <summary>Projects channel metadata for events, management and current-user reads.</summary>
internal static class TextChannelProjection
{
    private static TextChannelKind Kind(ChannelType type)
    {
        return type switch
        {
            ChannelType.Text => TextChannelKind.Text,
            ChannelType.Voice => TextChannelKind.Voice,
            ChannelType.Forum => TextChannelKind.Forum,
            ChannelType.ForumPost => TextChannelKind.ForumPost,
            _ => TextChannelKind.Category
        };
    }

    internal static TextChannelRecord ForManagement(Channel channel)
    {
        return Create(channel,
            true,
            (channel.Type == ChannelType.Text || channel.IsTemporary) && !channel.IsArchived);
    }

    internal static TextChannelEventChannelRecord ForEvent(Channel channel, bool isAnnouncement)
    {
        return new TextChannelEventChannelRecord(
            channel.Id, channel.Name, Kind(channel.Type), channel.ParentId, channel.Position, channel.ArchivedAt,
            channel.Version, channel.MaxParticipants, channel.MicrophoneBitrateKbps, channel.IsAfk, channel.IsTemporary,
            channel.TemporaryOwnerId, isAnnouncement, channel.IconKey);
    }

    internal static TextChannelRecord ForUser(Channel channel, EffectiveChannelPermissions permissions)
    {
        return Create(channel,
            permissions.CanRead,
            permissions.Has(ChannelPermission.ViewChannel | (channel.Type == ChannelType.ForumPost
                ? ChannelPermission.ReadForumHistory | ChannelPermission.SendForumReplies
                : ChannelPermission.SendMessages))
            && (channel.Type is ChannelType.Text or ChannelType.ForumPost || channel.IsTemporary) &&
            !channel.IsArchived,
            permissions.Permissions);
    }

    private static TextChannelRecord Create(Channel channel, bool canRead, bool canSend,
        ChannelPermission permissions = ChannelPermission.None)
    {
        return new TextChannelRecord(
            channel.Id, channel.Name, Kind(channel.Type), channel.ParentId, channel.Position, channel.ArchivedAt,
            channel.Version, channel.EventSequence, canRead, canSend, channel.MaxParticipants,
            channel.MicrophoneBitrateKbps,
            permissions, IsAfk: channel.IsAfk, IsTemporary: channel.IsTemporary,
            TemporaryOwnerId: channel.TemporaryOwnerId, IconKey: channel.IconKey);
    }
}
