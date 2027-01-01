namespace Rokat.Application.Channels;

public sealed record MessageSearchRecord(
    Guid MessageId,
    Guid ChannelId,
    string ChannelName,
    string AuthorDisplayName,
    string Preview,
    DateTimeOffset CreatedAt,
    Guid? ForumId = null,
    bool IsArchived = false,
    bool HasAttachments = false);

public sealed record MessageSearchPage(
    IReadOnlyList<MessageSearchRecord> Messages,
    string? NextCursor,
    bool IsComplete);

public sealed record MessageSearchPosition(long CreatedAtMilliseconds, Guid MessageId);

/// <summary>Reads message matches only from channels the requesting profile can read.</summary>
public interface IMessageSearchStore
{
    Task<MessageSearchPage> SearchAsync(Guid userId, string query, MessageSearchPosition? position,
        CancellationToken cancellationToken = default);

    Task<MessageSearchPage> SearchInForumAsync(Guid userId, Guid forumId, string query, MessageSearchPosition? position,
        CancellationToken cancellationToken = default);
}

/// <summary>Validates server-wide substring searches and bounds each result page.</summary>
public sealed class MessageSearchService(IMessageSearchStore store)
{
    private const int MinimumQueryLength = 3;
    private const int MaximumQueryLength = 200;
    public const int PageSize = 30;

    public Task<MessageSearchPage> SearchAsync(Guid userId, string? query, string? cursor = null,
        Guid? forumId = null,
        CancellationToken cancellationToken = default)
    {
        if (userId == Guid.Empty)
            throw new TextChannelException("Forbidden", "An authenticated user is required.");
        query = query?.Trim();
        if (query is null || query.Length < MinimumQueryLength || query.Length > MaximumQueryLength)
            throw new TextChannelException("InvalidRequest", "The search query is invalid.");
        var position = MessageSearchCursor.Decode(cursor, query, forumId);
        return forumId.HasValue
            ? store.SearchInForumAsync(userId, forumId.Value, query, position, cancellationToken)
            : store.SearchAsync(userId, query, position, cancellationToken);
    }
}
