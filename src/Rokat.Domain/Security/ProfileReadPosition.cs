namespace Rokat.Domain.Security;

/// <summary>Stores the greatest message sequence a profile has marked read for one channel or topic.</summary>
public sealed class ProfileReadPosition
{
    private ProfileReadPosition() { }

    public ProfileReadPosition(Guid userId, Guid scopeId, long sequence)
    {
        if (userId == Guid.Empty || scopeId == Guid.Empty || sequence < 0)
            throw new ArgumentOutOfRangeException(nameof(sequence));
        UserId = userId;
        ScopeId = scopeId;
        Sequence = sequence;
    }

    public Guid UserId { get; private set; }
    public Guid ScopeId { get; private set; }
    public long Sequence { get; private set; }

    public void Advance(long sequence)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sequence);
        if (sequence > Sequence) Sequence = sequence;
    }
}
