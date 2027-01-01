using System.Security.Cryptography;
using System.Text;
using Rokat.Application.Security;
using Rokat.Domain.Channels;

namespace Rokat.Application.Channels;

/// <summary>Represents a stable application error raised by a channel operation.</summary>
public sealed class TextChannelException(string code, string message, Exception? innerException = null,
    bool channelHidden = false)
    : Exception(message, innerException)
{
    public string Code { get; } = code;
    public bool ChannelHidden { get; } = channelHidden;
}

/// <summary>Validates text messages and history cursors before delegating atomic persistence.</summary>
public sealed class TextChannelService(ITextChannelStore store)
{
    public const int MaximumMessageLength = Message.MaximumContentLength;
    public const int DefaultHistoryLimit = 30;
    public const int MaximumHistoryLimit = 100;
    public const int DefaultReplayLimit = 50;
    public const int MaximumReplayLimit = 100;

    public Task<IReadOnlyList<TextChannelRecord>> GetChannelsAsync(Guid userId,
        CancellationToken cancellationToken = default)
    {
        EnsureUser(userId);
        return store.GetChannelsAsync(userId, cancellationToken);
    }

    public Task<TextChannelRecord?> GetChannelAsync(Guid userId, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        EnsureUser(userId);
        return channelId == Guid.Empty
            ? throw new TextChannelException("ChannelNotFound", "The channel was not found.")
            : store.GetChannelAsync(userId, channelId, cancellationToken);
    }

    /// <summary>Reads fresh access for the requested subscription and heartbeat channels together.</summary>
    public Task<IReadOnlyDictionary<Guid, TextChannelRecord>> GetChannelsAsync(Guid userId,
        IReadOnlyCollection<Guid> channelIds, CancellationToken cancellationToken = default)
    {
        EnsureUser(userId);
        ArgumentNullException.ThrowIfNull(channelIds);
        return channelIds.Any(id => id == Guid.Empty)
            ? throw new TextChannelException("ChannelNotFound", "The channel was not found.")
            : store.GetChannelsAsync(userId, channelIds, cancellationToken);
    }

    public Task<TextBootstrapRecord> GetBootstrapAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        EnsureUser(userId);
        return store.GetBootstrapAsync(userId, cancellationToken);
    }

    public Task<TextHistoryPage> GetHistoryAsync(Guid userId, Guid channelId, long? before, int limit,
        CancellationToken cancellationToken = default)
    {
        EnsureUser(userId);
        if (channelId == Guid.Empty) throw new TextChannelException("ChannelNotFound", "The channel was not found.");
        if (before is <= 0) throw new TextChannelException("MessageInvalid", "The history cursor is invalid.");
        if (limit <= 0) limit = DefaultHistoryLimit;
        if (limit > MaximumHistoryLimit) limit = MaximumHistoryLimit;
        return store.GetHistoryAsync(userId, channelId, before, limit, cancellationToken);
    }

    public Task<TextHistoryPage> GetNewerHistoryAsync(Guid userId, Guid channelId, long after, int limit,
        CancellationToken cancellationToken = default)
    {
        EnsureUser(userId);
        if (channelId == Guid.Empty) throw new TextChannelException("ChannelNotFound", "The channel was not found.");
        if (after < 0) throw new TextChannelException("MessageInvalid", "The history cursor is invalid.");
        if (limit <= 0) limit = DefaultHistoryLimit;
        if (limit > MaximumHistoryLimit) limit = MaximumHistoryLimit;
        return store.GetNewerHistoryAsync(userId, channelId, after, limit, cancellationToken);
    }

    public Task<TextEventReplayPage> GetEventsAsync(Guid userId, Guid channelId, long after, int limit,
        CancellationToken cancellationToken = default)
    {
        EnsureUser(userId);
        if (channelId == Guid.Empty) throw new TextChannelException("ChannelNotFound", "The channel was not found.");
        if (after < 0) throw new TextChannelException("MessageInvalid", "The event cursor is invalid.");
        if (limit <= 0) limit = DefaultReplayLimit;
        if (limit > MaximumReplayLimit) limit = MaximumReplayLimit;
        return store.GetEventsAsync(userId, channelId, after, limit, cancellationToken);
    }

    public async Task<StoredMessageMutationResult> SendMessageAsync(SessionPrincipal actor, Guid channelId,
        Guid clientMessageId,
        string? content, IReadOnlyList<Guid>? attachmentIds,
        Guid? replyToMessageId = null,
        int? voiceDurationMilliseconds = null, CancellationToken cancellationToken = default)
    {
        var userId = actor.UserId;
        EnsureUser(userId);
        if (channelId == Guid.Empty || clientMessageId == Guid.Empty)
            throw new TextChannelException("MessageInvalid", "The message identifiers are invalid.");
        var submission = ChannelRuleErrors.Apply(() =>
            new MessageSubmission(content, attachmentIds, voiceDurationMilliseconds, replyToMessageId));
        var hashInput = string.Join("\n",
            new[]
            {
                submission.Content,
                submission.VoiceDurationMilliseconds?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "text"
            }.Concat(submission.AttachmentIds.Select(x => x.ToString("N"))));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashInput)));
        return await HideInaccessibleChannelAsync(
            store.SendMessageAsync(actor, channelId, clientMessageId, submission, hash, cancellationToken));
    }

    public async Task<StoredMessageMutationResult> EditMessageAsync(SessionPrincipal actor, Guid requestId,
        Guid channelId,
        Guid messageId, long expectedVersion,
        string? content,
        IReadOnlyList<Guid>? removedAttachmentIds = null, CancellationToken cancellationToken = default)
    {
        var userId = actor.UserId;
        EnsureUser(userId);
        if (requestId == Guid.Empty || messageId == Guid.Empty || expectedVersion < 1 ||
            content?.Length > MaximumMessageLength)
            throw new TextChannelException("MessageInvalid", "The message edit is invalid.");
        return await HideInaccessibleChannelAsync(store.EditMessageAsync(actor, requestId, channelId, messageId,
            expectedVersion, content ?? string.Empty, removedAttachmentIds, cancellationToken));
    }

    public async Task<StoredMessageMutationResult> DeleteMessageAsync(SessionPrincipal actor, Guid requestId,
        Guid channelId,
        Guid messageId, long expectedVersion,
        bool moderator = false, CancellationToken cancellationToken = default)
    {
        var userId = actor.UserId;
        EnsureUser(userId);
        if (requestId == Guid.Empty || messageId == Guid.Empty || expectedVersion < 1)
            throw new TextChannelException("MessageInvalid", "The message deletion is invalid.");
        return await HideInaccessibleChannelAsync(store.DeleteMessageAsync(actor, requestId, channelId, messageId,
            expectedVersion, moderator, cancellationToken));
    }

    private static async Task<TResult> HideInaccessibleChannelAsync<TResult>(Task<TResult> operation)
    {
        try
        {
            return await operation;
        }
        catch (TextChannelException exception) when (exception.ChannelHidden)
        {
            throw new TextChannelException("ChannelNotFound", "The channel was not found.", exception);
        }
    }

    private static void EnsureUser(Guid userId)
    {
        if (userId == Guid.Empty) throw new TextChannelException("Forbidden", "An authenticated user is required.");
    }

}
