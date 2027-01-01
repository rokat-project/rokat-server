namespace Rokat.Domain.Operations;

/// <summary>References a message published while its channel was selected for announcements.</summary>
public sealed class NewsActivity(DateTimeOffset occurredAtUtc, Guid channelId, Guid messageId, Guid selectionId)
{
    public long Id { get; private set; }
    public DateTimeOffset OccurredAtUtc { get; private set; } = occurredAtUtc.ToUniversalTime();
    public Guid ChannelId { get; private set; } = channelId;
    public Guid MessageId { get; private set; } = messageId;
    public Guid SelectionId { get; private set; } = selectionId;
}
