namespace Rokat.Domain.Security;

/// <summary>Stores whether one channel or topic is muted across a profile's devices.</summary>
public sealed class ProfileChannelPreference
{
    private ProfileChannelPreference() { }

    public ProfileChannelPreference(Guid userId, Guid scopeId, bool isMuted)
    {
        if (userId == Guid.Empty || scopeId == Guid.Empty)
            throw new ArgumentException("Profile and scope identities are required.");
        UserId = userId;
        ScopeId = scopeId;
        IsMuted = isMuted;
    }

    public Guid UserId { get; private set; }
    public Guid ScopeId { get; private set; }
    public bool IsMuted { get; private set; }

    public void SetMuted(bool isMuted) => IsMuted = isMuted;
}
