namespace Rokat.Domain.Security;

/// <summary>Stores the selector and verifier hash used to recover a local profile.</summary>
public sealed class ProfileCredential
{
    private ProfileCredential()
    {
    }

    public ProfileCredential(Guid userId, string selector, string verifierHash)
    {
        if (userId == Guid.Empty) throw new ArgumentException("User identity is required.", nameof(userId));
        ArgumentException.ThrowIfNullOrWhiteSpace(selector);
        ArgumentException.ThrowIfNullOrWhiteSpace(verifierHash);
        UserId = userId;
        Selector = selector;
        VerifierHash = verifierHash;
    }

    public Guid UserId { get; private set; }
    public string Selector { get; private set; } = string.Empty;
    public string VerifierHash { get; private set; } = string.Empty;
}
