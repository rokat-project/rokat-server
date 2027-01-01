using System.Text.Json;

namespace Rokat.Domain.Moderation;

/// <summary>Owns one versioned automoderation rule and prevents partial or incompatible edits.</summary>
public sealed class AutoModRule
{
    private AutoModRule()
    {
    }

    public AutoModRule(Guid id, Guid creatorId, AutoModDefinition definition, DateTimeOffset now)
    {
        Id = id;
        CreatedBy = creatorId;
        ConfiguredBy = creatorId;
        CreatedAt = UpdatedAt = now;
        Replace(definition, false, 0, now);
    }

    public Guid Id { get; private set; }
    public Guid CreatedBy { get; private set; }
    public Guid ConfiguredBy { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public string Name { get; private set; } = "";
    public AutoModTrigger Trigger { get; private set; }
    public bool Enabled { get; private set; }
    public long Version { get; private set; }
    public string DefinitionJson { get; private set; } = "";

    public AutoModDefinition Definition()
    {
        return JsonSerializer.Deserialize<AutoModDefinition>(DefinitionJson)!;
    }

    public void Replace(AutoModDefinition definition, bool enabled, long expectedVersion, DateTimeOffset now,
        Guid? configuredBy = null)
    {
        if (Version != expectedVersion) throw new AutoModRuleException("Conflict", "The rule changed.");
        if (Version > 0 && definition.Trigger != Trigger)
            throw new AutoModRuleException("AutoModInvalid", "A rule's trigger type cannot be changed.");
        var validated = AutoModPolicy.Validate(definition);
        Name = validated.Name;
        Trigger = validated.Trigger;
        Enabled = enabled;
        DefinitionJson = JsonSerializer.Serialize(validated);
        UpdatedAt = now;
        Version = expectedVersion + 1;
        if (configuredBy.HasValue) ConfiguredBy = configuredBy.Value;
    }
}

/// <summary>Records one durable moderation decision and its private content with optimistic feedback edits.</summary>
public sealed class AutoModEvent
{
    private AutoModEvent()
    {
    }

    public AutoModEvent(Guid id, Guid userId, Guid channelId, Guid requestId, string eventType,
        string content, string matchesJson, string actionsJson, bool blocked, DateTimeOffset now)
    {
        Id = id;
        UserId = userId;
        ChannelId = channelId;
        RequestId = requestId;
        EventType = eventType;
        Content = content;
        MatchesJson = matchesJson;
        ActionsJson = actionsJson;
        Blocked = blocked;
        CreatedAt = now;
    }

    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public Guid ChannelId { get; private set; }
    public Guid RequestId { get; private set; }
    public string EventType { get; private set; } = "";
    public string? Content { get; private set; }
    public string MatchesJson { get; private set; } = "[]";
    public string ActionsJson { get; private set; } = "[]";
    public bool Blocked { get; private set; }
    public Guid? MessageId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public bool FalsePositive { get; private set; }
    public string? Comment { get; private set; }
    public long Version { get; private set; } = 1;

    public void AttachMessage(Guid id)
    {
        MessageId = id;
    }

    public void RecordDelivery(string actionsJson)
    {
        ActionsJson = actionsJson;
        Version++;
    }

    public void Review(long expected, bool falsePositive, string? comment)
    {
        if (Version != expected) throw new AutoModRuleException("Conflict", "The event changed.");
        if (comment?.Length > 1000) throw new AutoModRuleException("AutoModInvalid", "The comment is too long.");
        FalsePositive = falsePositive;
        Comment = comment;
        Version = expected + 1;
    }
}

public sealed record AutoModReceipt(
    Guid ActorId,
    Guid RequestId,
    string Operation,
    string PayloadHash,
    string ResultJson,
    DateTimeOffset CreatedAt);

/// <summary>Retries post-commit notifications and media revocation without retaining protected content.</summary>
public sealed class AutoModDelivery(Guid id, Guid userId, string kind, DateTimeOffset createdAt, Guid? eventId = null)
{
    public Guid Id { get; private set; } = id;
    public Guid UserId { get; private set; } = userId;
    public string Kind { get; private set; } = kind;
    public DateTimeOffset CreatedAt { get; private set; } = createdAt;
    public Guid? EventId { get; private set; } = eventId;
    public DateTimeOffset? CompletedAt { get; private set; }
    public DateTimeOffset? ExpiredAt { get; private set; }
    public long Generation { get; private set; } = 1;
    public Guid? PendingTimeoutUserId { get; private set; } = kind == "Timeout" ? userId : null;
    public DateTimeOffset NextAttemptAt { get; private set; } = createdAt;
    public int Attempts { get; private set; }

    /// <summary>Coalesces a new required reconciliation without allowing an older in-flight attempt to acknowledge it.</summary>
    public void RequestTimeoutAgain(DateTimeOffset now)
    {
        if (Kind != "Timeout" || CompletedAt is not null)
            throw new InvalidOperationException("Only pending timeout work can be coalesced.");
        Generation = checked(Generation + 1);
        NextAttemptAt = now;
        Attempts = 0;
    }

    private void Complete(DateTimeOffset now)
    {
        CompletedAt = now;
        PendingTimeoutUserId = null;
    }

    public bool CompleteExpected(long generation, DateTimeOffset now)
    {
        if (Generation != generation || CompletedAt is not null) return false;
        Complete(now);
        return true;
    }

    public bool DeferExpected(long generation, DateTimeOffset nextAttempt)
    {
        if (Generation != generation || CompletedAt is not null) return false;
        NextAttemptAt = nextAttempt;
        Attempts = Math.Min(Attempts, int.MaxValue - 1) + 1;
        return true;
    }

    /// <summary>Retires an obsolete notification while retaining every pending required security effect.</summary>
    public void Expire(DateTimeOffset now)
    {
        if (Kind == "Timeout") throw new InvalidOperationException("Required reconciliation cannot expire.");
        if (CompletedAt is not null) return;
        ExpiredAt = now;
        Complete(now);
    }
}

/// <summary>Owns a durable member timeout; automatic sanctions can extend but never shorten it.</summary>
public sealed class MemberTimeout
{
    private MemberTimeout()
    {
    }

    public MemberTimeout(Guid userId)
    {
        UserId = userId;
    }

    public Guid UserId { get; private set; }
    public DateTimeOffset? ExpiresAt { get; private set; }
    public string? Reason { get; private set; }
    public string? Source { get; private set; }
    public DateTimeOffset? EndedAt { get; private set; }
    public long Version { get; private set; }

    public bool IsActive(DateTimeOffset now)
    {
        return ExpiresAt > now;
    }

    public void Change(DateTimeOffset? until, string? reason, string source, DateTimeOffset now,
        long? expectedVersion = null, bool extendOnly = false)
    {
        var currentVersion = expectedVersion ?? Version;
        if (Version != currentVersion) throw new AutoModRuleException("Conflict", "The timeout changed.");
        if ((until.HasValue && (until <= now || until > now.AddDays(28))) || reason?.Length > 512)
            throw new AutoModRuleException("AutoModInvalid", "The timeout is invalid.");
        if (extendOnly && ExpiresAt >= until) return;
        ExpiresAt = until;
        Reason = reason;
        Source = source;
        EndedAt = until is null ? now.ToUniversalTime() : null;
        Version = currentVersion + 1;
    }

    /// <summary>Erases completed sanction details while preserving the live profile's optimistic concurrency counter.</summary>
    public bool ForgetCompletedDetails(DateTimeOffset cutoff)
    {
        var ended = EndedAt ?? ExpiresAt;
        if (ended is null || ended >= cutoff) return false;
        ExpiresAt = null;
        Reason = null;
        Source = null;
        EndedAt = null;
        return true;
    }
}

/// <summary>Stores global automoderation state and provides the lock identity for moderation changes.</summary>
public sealed class AutoModSettings
{
    public int Id { get; private set; } = 1;
    public bool Enabled { get; private set; } = true;
    public long Version { get; private set; } = 1;

    /// <summary>Changes live moderation state using the caller's expected version.</summary>
    public void SetEnabled(bool enabled, long expectedVersion)
    {
        if (Version != expectedVersion)
            throw new AutoModRuleException("Conflict", "Automoderation settings changed.");
        if (Enabled == enabled) return;
        var nextVersion = checked(expectedVersion + 1);
        Enabled = enabled;
        Version = nextVersion;
    }
}
