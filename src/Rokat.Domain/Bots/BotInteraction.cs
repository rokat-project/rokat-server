namespace Rokat.Domain.Bots;

public enum BotInteractionState
{
    Pending,
    Completed,
    Failed,
    Expired,
    Cancelled,
    CancellationRequested,
    WaitingForInput
}

/// <summary>Owns the identity, immutable visibility and bounded execution of one addressed bot command.</summary>
public sealed class BotInteraction
{
    public static readonly TimeSpan MaximumResponseTime = TimeSpan.FromMinutes(10);

    private BotInteraction()
    {
    }

    public BotInteraction(Guid id, Guid requestId, string requestHash, Guid installationId, Guid channelId,
        Guid userId, string userDisplayName, string commandKey, string commandJson, string commandSignature,
        string argumentsJson, bool isPublic, DateTimeOffset now, string kind = "Command", string? callbackData = null,
        string? valuesJson = null, Guid? sourceId = null, bool allowSelectedFilePublication = false)
    {
        if (new[] { id, requestId, installationId, channelId, userId }.Any(x => x == Guid.Empty))
            throw new ArgumentException("Interaction identities are required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(commandKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(commandJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(commandSignature);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestHash);
        Id = id;
        RequestId = requestId;
        RequestHash = requestHash;
        InstallationId = installationId;
        ChannelId = channelId;
        UserId = userId;
        UserDisplayName = userDisplayName;
        CommandKey = commandKey;
        CommandJson = commandJson;
        CommandSignature = commandSignature;
        ArgumentsJson = argumentsJson;
        IsPublic = isPublic;
        AllowSelectedFilePublication = allowSelectedFilePublication;
        Kind = kind;
        CallbackData = callbackData;
        ValuesJson = valuesJson;
        SourceId = sourceId;
        OperationId = id;
        RequiresCommandValidation = kind == "Command";
        // Keep in-memory and persisted SQLite deadlines at the same millisecond precision.
        CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(now.ToUnixTimeMilliseconds());
        ExpiresAt = CreatedAt.AddHours(24);
    }

    public string Kind { get; private set; } = "Command";
    public string? CallbackData { get; private set; }
    public string? ValuesJson { get; private set; }
    public Guid? SourceId { get; private set; }
    public Guid Id { get; private set; }
    public Guid RequestId { get; private set; }
    public string RequestHash { get; private set; } = string.Empty;
    public Guid InstallationId { get; private set; }
    public Guid ChannelId { get; private set; }
    public Guid UserId { get; private set; }
    public string UserDisplayName { get; private set; } = string.Empty;
    public string CommandKey { get; private set; } = string.Empty;
    public string CommandJson { get; private set; } = string.Empty;
    public string CommandSignature { get; private set; } = string.Empty;
    public string ArgumentsJson { get; private set; } = "{}";
    public bool IsPublic { get; private set; }
    public bool AllowSelectedFilePublication { get; private set; }
    public BotInteractionState State { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }

    public DateTimeOffset ResponseDeadlineAt => CreatedAt + MaximumResponseTime < ExpiresAt
        ? CreatedAt + MaximumResponseTime
        : ExpiresAt;

    public long Version { get; private set; } = 1;
    public string? Content { get; private set; }
    public string? ErrorCode { get; private set; }
    public Guid? PublicMessageId { get; private set; }
    public Guid? ResponseRequestId { get; private set; }
    public string? ResponseHash { get; private set; }

    public bool IsPending => State is BotInteractionState.Pending or BotInteractionState.CancellationRequested
        or BotInteractionState.WaitingForInput;

    public string? ContextJson { get; private set; }
    public bool HasSelectedText { get; private set; }
    public bool AllowSelectedTextPublication { get; private set; }
    public string? ComponentKey { get; private set; }
    public long? SourceVersion { get; private set; }
    public Guid? SourcePublicMessageId { get; private set; }
    public Guid? OriginInteractionId { get; private set; }
    public Guid OperationId { get; private set; }
    public bool RequiresCommandValidation { get; private set; }
    public bool HasPrivateInput { get; private set; }
    public bool AllowInputPublication { get; private set; }

    public void SetPrivateInput(bool hasInput, bool allowPublication)
    {
        HasPrivateInput = hasInput;
        AllowInputPublication = allowPublication;
    }

    public void ContinueFrom(Guid originId, Guid operationId, DateTimeOffset expiresAt, bool requiresCommandValidation)
    {
        if (originId == Guid.Empty || operationId == Guid.Empty || expiresAt <= CreatedAt || expiresAt > ExpiresAt)
            throw new ArgumentException("A continuation must retain its live original operation and deadline.");
        OriginInteractionId = originId;
        OperationId = operationId;
        ExpiresAt = expiresAt;
        RequiresCommandValidation = requiresCommandValidation;
    }

    public void LimitLifetime(DateTimeOffset deadline)
    {
        if (deadline <= CreatedAt) throw new BotRuleException("BotComponentExpired", "The source lifetime ended.");
        if (deadline < ExpiresAt) ExpiresAt = deadline;
    }

    public void RequestInput(long expectedVersion, DateTimeOffset now)
    {
        RequireVersion(expectedVersion);
        RequireResponseTime(now);
        if (State is not (BotInteractionState.Pending or BotInteractionState.Completed) || now >= ExpiresAt)
            throw new BotRuleException("BotInteractionNotPending", "This operation cannot request user input.");
        State = BotInteractionState.WaitingForInput;
        Version = checked(Version + 1);
    }

    public void AcceptInput(long expectedVersion, DateTimeOffset now)
    {
        RequireVersion(expectedVersion);
        if (State != BotInteractionState.WaitingForInput || now >= ExpiresAt)
            throw new BotRuleException("BotInteractionNotWaiting", "This operation is not waiting for user input.");
        State = BotInteractionState.Completed;
        Version = checked(Version + 1);
    }


    public void SetContext(string? contextJson, bool hasSelectedText, bool allowPublication)
    {
        ContextJson = contextJson;
        HasSelectedText = hasSelectedText;
        AllowSelectedTextPublication = allowPublication;
    }

    public void SetSourceContext(string componentKey, long sourceVersion, Guid? publicMessageId,
        Guid? originInteractionId, Guid operationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(componentKey);
        if (sourceVersion < 1 || operationId == Guid.Empty)
            throw new ArgumentException("Source version and operation are required.");
        ComponentKey = componentKey;
        SourceVersion = sourceVersion;
        SourcePublicMessageId = publicMessageId;
        OriginInteractionId = originInteractionId;
        OperationId = operationId;
    }

    public void ReportProgress(long expectedVersion, DateTimeOffset now)
    {
        RequireVersion(expectedVersion);
        RequireResponseTime(now);
        if (State != BotInteractionState.Pending || now >= ExpiresAt)
            throw new BotRuleException("BotInteractionNotPending", "Only a pending operation accepts progress.");
        Version = checked(Version + 1);
    }

    public void RequestCancellation(long expectedVersion, DateTimeOffset now)
    {
        RequireVersion(expectedVersion);
        if (State is not (BotInteractionState.Pending or BotInteractionState.WaitingForInput) || now >= ExpiresAt)
            throw new BotRuleException("BotInteractionNotPending", "Only an active operation accepts cancellation.");
        if (State == BotInteractionState.WaitingForInput)
        {
            State = BotInteractionState.Cancelled;
            Version = checked(Version + 1);
            return;
        }

        RequireResponseTime(now);
        State = BotInteractionState.CancellationRequested;
        Version = checked(Version + 1);
    }

    public void AcknowledgeCancellation(long expectedVersion, DateTimeOffset now)
    {
        RequireVersion(expectedVersion);
        RequireResponseTime(now);
        if (State != BotInteractionState.CancellationRequested || now >= ExpiresAt)
            throw new BotRuleException("BotCancellationNotRequested",
                "Cancellation was not requested or the operation already finished.");
        State = BotInteractionState.Cancelled;
        Version = checked(Version + 1);
    }

    /// <summary>Ordinary messages may precede or follow the single explicit response.</summary>
    public void RequireInitialResponse()
    {
        if (ResponseRequestId.HasValue)
            throw new BotRuleException("Conflict", "The interaction already has a result.");
    }

    public void RequireResponseTime(DateTimeOffset now)
    {
        if (now >= ResponseDeadlineAt)
            throw new BotRuleException("BotInteractionExpired",
                "The maximum response time of ten minutes has elapsed.");
    }

    private void RequireVersion(long expectedVersion)
    {
        if (Version != expectedVersion)
            throw new BotRuleException("Conflict", "The operation changed; read its current state.");
    }

    public bool HasReachedDeadline(DateTimeOffset now)
    {
        return now >= (State == BotInteractionState.WaitingForInput ? ExpiresAt : ResponseDeadlineAt);
    }

    public bool Expire(DateTimeOffset now)
    {
        if (!IsPending || !HasReachedDeadline(now)) return false;
        State = BotInteractionState.Expired;
        Version = checked(Version + 1);
        return true;
    }

    public bool Cancel()
    {
        if (!IsPending) return false;
        State = BotInteractionState.Cancelled;
        Version = checked(Version + 1);
        return true;
    }

    /// <summary>Records the single explicit response, retaining its identity across subsequent messages.</summary>
    public bool Complete(Guid requestId, string responseHash, string? content, string? errorCode,
        Guid? publicMessageId, DateTimeOffset now)
    {
        if (requestId == Guid.Empty) throw new ArgumentException("RequestId is required.");
        if (ResponseRequestId == requestId)
        {
            return ResponseHash == responseHash
                ? false
                : throw new BotRuleException("Conflict", "The response request identity was reused with another payload.");
        }

        SetResult(content, errorCode, publicMessageId, now, initialResponse: true);
        ResponseRequestId = requestId;
        ResponseHash = responseHash;
        return true;
    }

    /// <summary>Ordinary messages have their own receipts and do not consume the response identity.</summary>
    public void RecordMessage(string content, Guid? publicMessageId, DateTimeOffset now)
    {
        SetResult(content, null, publicMessageId, now, initialResponse: false);
    }

    private void SetResult(string? content, string? errorCode, Guid? publicMessageId, DateTimeOffset now,
        bool initialResponse)
    {
        RequireResponseTime(now);
        if (initialResponse) RequireInitialResponse();
        if (State is BotInteractionState.Cancelled or BotInteractionState.Expired or BotInteractionState.Failed ||
            now >= ExpiresAt)
            throw new InvalidOperationException("The command has expired or was cancelled.");
        if (string.IsNullOrWhiteSpace(content) && string.IsNullOrWhiteSpace(errorCode))
            throw new ArgumentException("A response or error is required.");
        if (content?.Length > 4000 || errorCode?.Length > 64)
            throw new ArgumentException("The response is too long.");
        if (!IsPublic && publicMessageId.HasValue)
            throw new ArgumentException("A private interaction cannot publish its response.");
        State = errorCode is null ? BotInteractionState.Completed : BotInteractionState.Failed;
        if (!ResponseRequestId.HasValue)
        {
            Content = publicMessageId.HasValue ? content : null;
            ErrorCode = errorCode;
            PublicMessageId = publicMessageId;
        }
        Version = checked(Version + 1);
    }
}

/// <summary>Allocates a monotonically increasing recovery cursor for an installation's private command stream.</summary>
public sealed class BotInteractionStream
{
    private BotInteractionStream()
    {
    }

    public BotInteractionStream(Guid installationId)
    {
        InstallationId = installationId;
    }

    public Guid InstallationId { get; private set; }
    public long Sequence { get; private set; }

    public long Advance()
    {
        return Sequence = checked(Sequence + 1);
    }
}

/// <summary>Retains an immutable addressed interaction event without exposing it in the channel event log.</summary>
public sealed class BotInteractionEvent
{
    private BotInteractionEvent()
    {
    }

    public BotInteractionEvent(Guid eventId, Guid installationId, long sequence, Guid interactionId,
        Guid userId, Guid channelId, string payload, DateTimeOffset now, DateTimeOffset? expiresAt = null)
    {
        EventId = eventId;
        InstallationId = installationId;
        Sequence = sequence;
        InteractionId = interactionId;
        UserId = userId;
        ChannelId = channelId;
        Payload = payload;
        CreatedAt = now;
        ExpiresAt = expiresAt ?? now.AddHours(24);
    }

    public Guid EventId { get; private set; }
    public Guid InstallationId { get; private set; }
    public long Sequence { get; private set; }
    public Guid InteractionId { get; private set; }
    public Guid UserId { get; private set; }
    public Guid ChannelId { get; private set; }
    public string Payload { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset? NotifiedAt { get; private set; }
}
