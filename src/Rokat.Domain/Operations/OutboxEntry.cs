namespace Rokat.Domain.Operations;

/// <summary>Tracks pending delivery attempts until a persisted channel event is acknowledged.</summary>
public sealed class OutboxEntry
{
    private OutboxEntry()
    {
    }

    public OutboxEntry(Guid eventId, DateTimeOffset nextAttemptAt)
    {
        if (eventId == Guid.Empty) throw new ArgumentException("Event identity is required.", nameof(eventId));
        EventId = eventId;
        NextAttemptAt = nextAttemptAt.ToUniversalTime();
    }

    public Guid EventId { get; private set; }
    public int Attempts { get; private set; }
    public DateTimeOffset NextAttemptAt { get; private set; }

    /// <summary>Schedules another attempt for this pending delivery.</summary>
    public void RegisterFailure(DateTimeOffset nextAttemptAt)
    {
        Attempts++;
        NextAttemptAt = nextAttemptAt.ToUniversalTime();
    }
}
