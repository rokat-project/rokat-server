using Rokat.Application.Security;

namespace Rokat.Application.Channels;

/// <summary>Validates reaction requests before the store authorizes and commits them atomically.</summary>
public sealed class TextReactionService(ITextReactionStore store)
{
    public Task<StoredReactionMutationResult> AddAsync(SessionPrincipal actor, Guid requestId, Guid channelId,
        Guid messageId, string? emoji, long? expectedMessageVersion, CancellationToken cancellationToken = default) =>
        MutateAsync(actor, requestId, channelId, messageId, emoji, expectedMessageVersion, add: true, cancellationToken);

    public Task<StoredReactionMutationResult> RemoveAsync(SessionPrincipal actor, Guid requestId, Guid channelId,
        Guid messageId, string? emoji, long? expectedMessageVersion, CancellationToken cancellationToken = default) =>
        MutateAsync(actor, requestId, channelId, messageId, emoji, expectedMessageVersion, add: false, cancellationToken);

    private Task<StoredReactionMutationResult> MutateAsync(SessionPrincipal actor, Guid requestId, Guid channelId,
        Guid messageId, string? emoji, long? expectedMessageVersion, bool add, CancellationToken cancellationToken)
    {
        if (actor.UserId == Guid.Empty || requestId == Guid.Empty || channelId == Guid.Empty || messageId == Guid.Empty ||
            string.IsNullOrWhiteSpace(emoji) || emoji.Length > 128 || expectedMessageVersion is <= 0)
            throw new TextChannelException("MessageInvalid", "The reaction request is invalid.");

        return add
            ? store.AddAsync(actor, requestId, channelId, messageId, emoji, expectedMessageVersion, cancellationToken)
            : store.RemoveAsync(actor, requestId, channelId, messageId, emoji, expectedMessageVersion, cancellationToken);
    }
}
