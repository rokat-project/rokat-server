namespace Rokat.Domain.Channels;

/// <summary>Maintains the independently versioned ballot of one local profile, including withdrawn ballots.</summary>
public sealed class PollBallot
{
    private PollBallot()
    {
    }

    public PollBallot(Guid messageId, Guid userId)
    {
        if (messageId == Guid.Empty || userId == Guid.Empty)
            throw new ArgumentException("Poll and voter identities are required.");
        MessageId = messageId;
        UserId = userId;
    }

    public Guid MessageId { get; private set; }
    public Guid UserId { get; private set; }
    public long Version { get; private set; }
    public bool HasVote { get; private set; }

    internal void RecordVote(bool hasVote)
    {
        HasVote = hasVote;
        Version++;
    }
}
