namespace Rokat.Domain.Channels;

/// <summary>Protects the identity, text and position of one immutable poll answer.</summary>
public sealed class PollOption
{
    private PollOption()
    {
    }

    public PollOption(Guid id, Guid messageId, string text, int position)
    {
        if (id == Guid.Empty || messageId == Guid.Empty)
            throw new ArgumentException("Poll answer identities are required.");
        if (string.IsNullOrWhiteSpace(text) || text.EnumerateRunes().Count() > 100)
            throw new ArgumentException("An answer requires at most 100 characters.", nameof(text));
        if (position is < 0 or >= 10) throw new ArgumentOutOfRangeException(nameof(position));
        Id = id;
        MessageId = messageId;
        Text = text;
        Position = position;
    }

    public Guid Id { get; private set; }
    public Guid MessageId { get; private set; }
    public string Text { get; private set; } = string.Empty;
    public int Position { get; private set; }
}
