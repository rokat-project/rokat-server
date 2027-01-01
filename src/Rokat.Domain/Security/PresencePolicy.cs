namespace Rokat.Domain.Security;

public enum ProfilePresence
{
    Offline,
    Online,
    Away,
    DoNotDisturb,
    Invisible
}

public readonly record struct PresenceActivity(bool Active, DateTimeOffset ExpiresAt);

/// <summary>Derives public presence from a persisted preference and fresh authenticated activity without revealing invisibility.</summary>
public static class PresencePolicy
{
    public static ProfilePresence Resolve(PresencePreference preference, DateTimeOffset? lastSeenAt,
        IEnumerable<PresenceActivity> observations, DateTimeOffset now, TimeSpan onlineLifetime,
        bool ownProfile = false)
    {
        var hasFreshObservation = false;
        var active = false;
        foreach (var source in observations)
        {
            if (source.ExpiresAt <= now) continue;
            hasFreshObservation = true;
            active |= source.Active;
        }

        var hasFreshPersistedActivity = lastSeenAt is { } seen && seen <= now && now - seen < onlineLifetime;
        if (!hasFreshObservation && !hasFreshPersistedActivity)
            return ProfilePresence.Offline;
        if (preference == PresencePreference.Invisible)
            return ownProfile ? ProfilePresence.Invisible : ProfilePresence.Offline;
        if (preference != PresencePreference.Online) return (ProfilePresence)(int)preference;
        if (active) return ProfilePresence.Online;
        return hasFreshObservation ? ProfilePresence.Away : ProfilePresence.Online;
    }
}
