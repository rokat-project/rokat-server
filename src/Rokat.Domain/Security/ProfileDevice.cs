namespace Rokat.Domain.Security;

/// <summary>Retains an exact hardware observation independently of the lifetime of its authentication sessions.</summary>
public sealed class ProfileDevice
{
    private ProfileDevice()
    {
    }

    public ProfileDevice(Guid id, Guid userId, int platform, string fingerprintIndex, DateTimeOffset observedAt,
        IEnumerable<ProfileDeviceComponent> components)
    {
        if (id == Guid.Empty || userId == Guid.Empty)
            throw new ArgumentException("Device and profile identities are required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprintIndex);
        var baseline = components.ToArray();
        if (baseline.Any(component => component.DeviceId != id) ||
            baseline.Select(component => component.Kind).Distinct(StringComparer.Ordinal).Count() != baseline.Length)
            throw new ArgumentException("Device components must belong to the device and have distinct kinds.",
                nameof(components));
        Id = id;
        UserId = userId;
        Platform = platform;
        FingerprintIndex = fingerprintIndex;
        FirstSeenAt = LastSeenAt = observedAt.ToUniversalTime();
        _components.AddRange(baseline);
    }

    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public int Platform { get; private set; }
    public string FingerprintIndex { get; private set; } = string.Empty;
    public DateTimeOffset FirstSeenAt { get; private set; }
    public DateTimeOffset LastSeenAt { get; private set; }
    private readonly List<ProfileDeviceComponent> _components = [];
    public IReadOnlyCollection<ProfileDeviceComponent> Components => _components.AsReadOnly();

    public void Observe(DateTimeOffset observedAt)
    {
        var utc = observedAt.ToUniversalTime();
        if (utc < FirstSeenAt) FirstSeenAt = utc;
        if (utc > LastSeenAt) LastSeenAt = utc;
    }
}

/// <summary>Validates one protected hardware component retained for a known profile device.</summary>
public sealed class ProfileDeviceComponent
{
    private ProfileDeviceComponent()
    {
    }

    public ProfileDeviceComponent(Guid id, Guid deviceId, string kind, string index, string protectedValue)
    {
        if (id == Guid.Empty || deviceId == Guid.Empty)
            throw new ArgumentException("Component and device identities are required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(index);
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedValue);
        if (kind.Length > 64 || index.Length > 128 || protectedValue.Length > 4096)
            throw new ArgumentException("Device component exceeds its storage bounds.");
        Id = id;
        DeviceId = deviceId;
        Kind = kind;
        Index = index;
        ProtectedValue = protectedValue;
    }

    public Guid Id { get; private set; }
    public Guid DeviceId { get; private set; }
    public string Kind { get; private set; } = string.Empty;
    public string Index { get; private set; } = string.Empty;
    public string ProtectedValue { get; private set; } = string.Empty;
}
