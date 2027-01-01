namespace Rokat.Domain.Channels;

/// <summary>Identifies one profile's durable first opening of a forum topic.</summary>
public sealed class ForumPostView
{
    private ForumPostView()
    {
    }

    public ForumPostView(Guid postId, Guid userId)
    {
        if (postId == Guid.Empty || userId == Guid.Empty)
            throw new ArgumentException("Topic and profile identities are required.");
        PostId = postId;
        UserId = userId;
    }

    public Guid PostId { get; private set; }
    public Guid UserId { get; private set; }
}
