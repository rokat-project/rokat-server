namespace Rokat.Domain.Bots;

/// <summary>Identifies channels created by an installation so access follows their ownership.</summary>
public sealed class BotCreatedResource(Guid installationId, Guid resourceId, string kind, DateTimeOffset createdAt)
{
    private BotCreatedResource() : this(Guid.Empty, Guid.Empty, string.Empty, default)
    {
    }

    public Guid InstallationId { get; private set; } = installationId;
    public Guid ResourceId { get; private set; } = resourceId;
    public string Kind { get; private set; } = kind;
    public DateTimeOffset CreatedAt { get; private set; } = createdAt;
}

/// <summary>Records a mutation's payload identity and durable result so retries cannot repeat its resource effect.</summary>
public sealed class BotResourceReceipt(
    Guid installationId,
    Guid requestId,
    string fingerprint,
    string resultJson,
    DateTimeOffset createdAt)
{
    private BotResourceReceipt() : this(Guid.Empty, Guid.Empty, string.Empty, string.Empty, default)
    {
    }

    public Guid InstallationId { get; private set; } = installationId;
    public Guid RequestId { get; private set; } = requestId;
    public string Fingerprint { get; private set; } = fingerprint;
    public string ResultJson { get; private set; } = resultJson;
    public DateTimeOffset CreatedAt { get; private set; } = createdAt;
}

/// <summary>Identifies a committed resource change without retaining historical private message or profile contents.</summary>
public sealed class BotResourceEvent(
    string category,
    Guid scopeId,
    Guid resourceId,
    long resourceVersion,
    string change,
    DateTimeOffset occurredAt)
{
    private BotResourceEvent() : this(string.Empty, Guid.Empty, Guid.Empty, 0, string.Empty, default)
    {
    }

    public long Sequence { get; private set; }
    public Guid EventId { get; private set; } = Guid.NewGuid();
    public string Category { get; private set; } = category;
    public Guid ScopeId { get; private set; } = scopeId;
    public Guid ResourceId { get; private set; } = resourceId;
    public long ResourceVersion { get; private set; } = resourceVersion;
    public string Change { get; private set; } = change;
    public DateTimeOffset OccurredAt { get; private set; } = occurredAt;
}

/// <summary>Binds temporary selected-file access to one accepted interaction, actor, installation and grant generation.</summary>
public sealed class BotSelectedFileGrant(
    Guid id,
    Guid installationId,
    Guid interactionId,
    Guid userId,
    Guid channelId,
    Guid uploadId,
    Guid fileId,
    long generation,
    DateTimeOffset expiresAt,
    bool allowPublication = false)
{
    private BotSelectedFileGrant() : this(Guid.Empty, Guid.Empty, Guid.Empty, Guid.Empty, Guid.Empty, Guid.Empty,
        Guid.Empty, 0, default)
    {
    }

    public Guid Id { get; private set; } = id;
    public Guid InstallationId { get; private set; } = installationId;
    public Guid InteractionId { get; private set; } = interactionId;
    public Guid UserId { get; private set; } = userId;
    public Guid ChannelId { get; private set; } = channelId;
    public Guid UploadId { get; private set; } = uploadId;
    public Guid FileId { get; private set; } = fileId;
    public long AuthorizationGeneration { get; private set; } = generation;
    public DateTimeOffset ExpiresAt { get; private set; } = expiresAt;
    public bool AllowPublication { get; private set; } = allowPublication;
}
