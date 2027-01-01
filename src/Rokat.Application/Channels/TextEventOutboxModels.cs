namespace Rokat.Application.Channels;

public sealed record PendingTextEventRecord(
    Guid EventId,
    TextChannelEventRecord Event,
    int Attempts);

/// <summary>Keeps round-robin scope progress across scoped dispatchers and excludes failed scopes during one drain.</summary>
public sealed class TextEventOutboxCursor
{
    public Guid? LastScopeId { get; set; }
    public HashSet<Guid> ExcludedScopeIds { get; } = [];

    public void ResetExclusions()
    {
        ExcludedScopeIds.Clear();
    }
}

/// <summary>Persistence boundary for durable text event delivery.</summary>
public interface ITextEventOutboxStore
{
    Task<IReadOnlyList<PendingTextEventRecord>> GetDueAsync(DateTimeOffset now, int limit,
        TextEventOutboxCursor cursor, CancellationToken cancellationToken = default);

    Task MarkDeliveredAsync(IReadOnlyCollection<Guid> eventIds,
        CancellationToken cancellationToken = default);

    Task RegisterFailureAsync(Guid eventId, DateTimeOffset nextAttemptAt,
        CancellationToken cancellationToken = default);
}
