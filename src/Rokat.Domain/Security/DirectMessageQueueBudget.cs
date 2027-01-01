namespace Rokat.Domain.Security;

/// <summary>Serializes admission against server-wide limits on encrypted messages and key claims.</summary>
public sealed class DirectMessageQueueBudget
{
    private DirectMessageQueueBudget()
    {
    }

    public const int SingletonId = 1;
    public const long MaximumPendingEnvelopes = 50_000;
    public const long MaximumPendingCharacters = 1_000_000_000;

    public long Id { get; private set; }
    public long Version { get; private set; }
}
