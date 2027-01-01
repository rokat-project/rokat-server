namespace Rokat.Domain.Security;

/// <summary>Captures the normalized network and hardware evidence used for a user session.</summary>
public sealed class SessionFingerprint
{
    private SessionFingerprint()
    {
    }

    public SessionFingerprint(Guid authSessionId, Guid userId, string? ipIndex, DateTimeOffset? observedAt = null,
        string? clientVersion = null)
    {
        if (authSessionId == Guid.Empty)
            throw new ArgumentException("Session identity is required.", nameof(authSessionId));
        if (userId == Guid.Empty) throw new ArgumentException("User identity is required.", nameof(userId));
        if (ipIndex is { Length: > 128 }) throw new ArgumentOutOfRangeException(nameof(ipIndex));

        AuthSessionId = authSessionId;
        UserId = userId;
        IpIndex = string.IsNullOrWhiteSpace(ipIndex) ? null : ipIndex;
        ObserveClient(clientVersion, observedAt ?? DateTimeOffset.UnixEpoch);
    }

    public Guid AuthSessionId { get; private set; }
    public Guid UserId { get; private set; }
    public string? IpIndex { get; private set; }
    public Guid? ProfileDeviceId { get; private set; }
    public DateTimeOffset ObservedAt { get; private set; }
    public string? ClientVersion { get; private set; }

    private readonly List<SessionFingerprintComponent> _hwidComponents = [];
    public IReadOnlyCollection<SessionFingerprintComponent> HwidComponents => _hwidComponents.AsReadOnly();

    public void Observe(string? ipIndex, IEnumerable<SessionFingerprintComponent> components,
        Guid? profileDeviceId = null, string? clientVersion = null, DateTimeOffset? observedAt = null)
    {
        if (profileDeviceId == Guid.Empty)
            throw new ArgumentException("A known device identity cannot be empty.", nameof(profileDeviceId));
        if (ipIndex is { Length: > 128 }) throw new ArgumentOutOfRangeException(nameof(ipIndex));
        var snapshot = components.ToArray();
        if (snapshot.Any(component => component.AuthSessionId != AuthSessionId) ||
            snapshot.Select(component => component.Kind).Distinct(StringComparer.Ordinal).Count() != snapshot.Length)
            throw new ArgumentException("Fingerprint components must belong to the session and have distinct kinds.",
                nameof(components));
        ObserveClient(clientVersion, observedAt ?? ObservedAt);
        IpIndex = string.IsNullOrWhiteSpace(ipIndex) ? null : ipIndex;
        ProfileDeviceId = profileDeviceId;
        _hwidComponents.Clear();
        _hwidComponents.AddRange(snapshot);
    }

    private void ObserveClient(string? clientVersion, DateTimeOffset observedAt)
    {
        if (clientVersion is { Length: > 128 })
            throw new ArgumentOutOfRangeException(nameof(clientVersion));
        ObservedAt = observedAt.ToUniversalTime();
        if (!string.IsNullOrWhiteSpace(clientVersion)) ClientVersion = clientVersion;
    }
}

/// <summary>Stores one normalized HWID component attached to an auth-session snapshot.</summary>
public sealed class SessionFingerprintComponent
{
    private SessionFingerprintComponent()
    {
    }

    public SessionFingerprintComponent(Guid id, Guid authSessionId, string kind, string index)
    {
        if (id == Guid.Empty) throw new ArgumentException("Component identity is required.", nameof(id));
        if (authSessionId == Guid.Empty)
            throw new ArgumentException("Session identity is required.", nameof(authSessionId));
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(index);
        if (kind.Length > 64 || index.Length > 128)
            throw new ArgumentException("Fingerprint component exceeds its storage bounds.");
        Id = id;
        AuthSessionId = authSessionId;
        Kind = kind;
        Index = index;
    }

    public Guid Id { get; private set; }
    public Guid AuthSessionId { get; private set; }
    public string Kind { get; private set; } = string.Empty;
    public string Index { get; private set; } = string.Empty;
}
