namespace Rokat.Domain.Channels;

/// <summary>Stores one immutable event in a channel's ordered event log.</summary>
public sealed class EventLog
{
    private EventLog()
    {
    }

    public EventLog(Guid eventId, Guid scopeId, long scopeSequence, ChannelEventType type, Guid messageId,
        DateTimeOffset createdAt, DateTimeOffset? expiresAt, string? payload = null)
        : this(eventId, scopeId, scopeSequence, type, (Guid?)messageId, createdAt, expiresAt, payload)
    {
    }

    public EventLog(Guid eventId, Guid scopeId, long scopeSequence, ChannelEventType type, Guid? messageId,
        DateTimeOffset createdAt, DateTimeOffset? expiresAt, string? payload = null)
    {
        if (eventId == Guid.Empty) throw new ArgumentException("Event identity is required.", nameof(eventId));
        if (scopeId == Guid.Empty) throw new ArgumentException("Scope identity is required.", nameof(scopeId));
        ArgumentOutOfRangeException.ThrowIfLessThan(scopeSequence, 1);
        if (messageId == Guid.Empty) throw new ArgumentException("Message identity is invalid.", nameof(messageId));
        if (!Enum.IsDefined(type)) throw new ArgumentOutOfRangeException(nameof(type));
        EventId = eventId;
        ScopeId = scopeId;
        ScopeSequence = scopeSequence;
        Type = type;
        MessageId = messageId;
        CreatedAt = createdAt.ToUniversalTime();
        ExpiresAt = expiresAt?.ToUniversalTime();
        Payload = payload;
    }

    public Guid EventId { get; private set; }
    public Guid ScopeId { get; private set; }
    public long ScopeSequence { get; private set; }
    public ChannelEventType Type { get; private set; }
    public Guid? MessageId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? ExpiresAt { get; private set; }
    public string? Payload { get; private set; }
}
