namespace Rokat.Domain.Channels;

/// <summary>Records one identified answer selected by a profile in a poll.</summary>
public sealed class PollSelection
{
    private PollSelection()
    {
    }

    public PollSelection(Guid messageId, Guid userId, Guid optionId)
    {
        if (messageId == Guid.Empty || userId == Guid.Empty || optionId == Guid.Empty)
            throw new ArgumentException("Poll, voter and answer identities are required.");
        MessageId = messageId;
        UserId = userId;
        OptionId = optionId;
    }

    public Guid MessageId { get; private set; }
    public Guid UserId { get; private set; }
    public Guid OptionId { get; private set; }
}
