using Rokat.Application.Security;

namespace Rokat.Application.Channels;

/// <summary>Persists poll and pin business rules together with durable, privacy-safe channel invalidations.</summary>
public interface IChatFeatureStore
{
    Task<TextMessageRecord> GetMessageAsync(Guid userId, Guid channelId, Guid messageId,
        CancellationToken cancellationToken = default);

    Task<LinkPreviewMessageRecord> GetLinkPreviewMessageAsync(Guid userId, Guid channelId, Guid messageId,
        CancellationToken cancellationToken = default);

    Task<TextMessageRecord> CreatePollAsync(SessionPrincipal actor, CreatePollRequest request,
        CancellationToken cancellationToken = default);

    Task<PollDto> GetPollAsync(Guid userId, Guid channelId, Guid messageId,
        CancellationToken cancellationToken = default);

    Task<PollDto> VoteAsync(SessionPrincipal actor, Guid channelId, Guid messageId, VotePollRequest request,
        CancellationToken cancellationToken = default);

    Task<PollDto> CloseAsync(SessionPrincipal actor, Guid channelId, Guid messageId, ClosePollRequest request,
        CancellationToken cancellationToken = default);

    Task<PollVotersResponse> GetVotersAsync(Guid userId, Guid channelId, Guid messageId, Guid optionId, int offset,
        int limit, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PinnedMessageRecord>> GetPinsAsync(Guid userId, Guid channelId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PinnedMessageRecord>> SetPinAsync(SessionPrincipal actor, Guid channelId, Guid messageId,
        SetMessagePinRequest request, CancellationToken cancellationToken = default);

    Task<int> CloseExpiredAsync(CancellationToken cancellationToken = default);
}

public sealed record PinnedMessageRecord(
    TextMessageRecord Message,
    Guid PinnedByUserId,
    string PinnedByDisplayName,
    DateTimeOffset PinnedAt);
