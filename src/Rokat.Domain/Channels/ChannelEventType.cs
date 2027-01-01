namespace Rokat.Domain.Channels;

/// <summary>Identifies the durable event kinds emitted for a channel.</summary>
public enum ChannelEventType
{
    MessageCreated = 0,
    MessageEdited = 1,
    MessageDeleted = 2,
    ChannelChanged = 3,

    // Numeric values also identify existing persisted application events.
    PermissionChanged = 6,
    ReactionAdded = 8,
    ReactionRemoved = 9,
    PollChanged = 10,
    PinsChanged = 11,
    ForumChanged = 12
}
