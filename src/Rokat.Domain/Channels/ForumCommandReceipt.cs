namespace Rokat.Domain.Channels;

/// <summary>Remembers the identity and target of an accepted forum command without caching private topic content.</summary>
public sealed class ForumCommandReceipt
{
    private ForumCommandReceipt()
    {
    }

    public ForumCommandReceipt(Guid actorId, Guid requestId, Guid forumId, Guid? postId, string fingerprint,
        DateTimeOffset createdAt, string? removedScopesJson = null)
    {
        ActorId = actorId;
        RequestId = requestId;
        ForumId = forumId;
        PostId = postId;
        Fingerprint = fingerprint;
        RemovedScopesJson = removedScopesJson;
        CreatedAt = createdAt.ToUniversalTime();
    }

    public Guid ActorId { get; private set; }
    public Guid RequestId { get; private set; }
    public Guid ForumId { get; private set; }
    public Guid? PostId { get; private set; }
    public string Fingerprint { get; private set; } = string.Empty;
    public string? RemovedScopesJson { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
