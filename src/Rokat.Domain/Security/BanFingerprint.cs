namespace Rokat.Domain.Security;

/// <summary>Identifies the protected value kind used by a ban rule.</summary>
public enum BanFingerprintKind
{
    Profile = 0,
    Ip = 1,
    Hwid = 2
}

/// <summary>Stores a searchable protected ban fingerprint without retaining raw secrets.</summary>
public sealed class BanFingerprint
{
    private BanFingerprint()
    {
    }

    public BanFingerprint(Guid id, Guid banRuleId, BanFingerprintKind kind, string index,
        string protectedValue, Guid? userId = null, int hardwarePlatform = 0, Guid? profileDeviceId = null)
    {
        if (id == Guid.Empty) throw new ArgumentException("Fingerprint identity is required.", nameof(id));
        if (banRuleId == Guid.Empty) throw new ArgumentException("Ban identity is required.", nameof(banRuleId));
        ArgumentException.ThrowIfNullOrWhiteSpace(index);
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedValue);
        if (!Enum.IsDefined(kind) || index.Length > 128 || protectedValue.Length > 4096)
            throw new ArgumentException("Invalid ban fingerprint kind or size.");
        if (kind == BanFingerprintKind.Profile && (userId is null || userId == Guid.Empty))
            throw new ArgumentException("Profile fingerprints require a user identity.", nameof(userId));
        if (kind != BanFingerprintKind.Profile && userId is not null)
            throw new ArgumentException("Only profile fingerprints can have a user identity.", nameof(userId));
        if (profileDeviceId == Guid.Empty || (profileDeviceId is not null && kind != BanFingerprintKind.Hwid))
            throw new ArgumentException("Only hardware fingerprints can reference a device.", nameof(profileDeviceId));

        Id = id;
        BanRuleId = banRuleId;
        Kind = kind;
        Index = index;
        ProtectedValue = protectedValue;
        UserId = userId;
        HardwarePlatform = hardwarePlatform;
        ProfileDeviceId = profileDeviceId;
    }

    public Guid Id { get; private set; }
    public Guid BanRuleId { get; private set; }
    public BanFingerprintKind Kind { get; private set; }
    public Guid? UserId { get; private set; }
    public int HardwarePlatform { get; private set; }
    public Guid? ProfileDeviceId { get; private set; }
    public string Index { get; private set; } = string.Empty;
    public string ProtectedValue { get; private set; } = string.Empty;
    private readonly List<HwidComponent> _hwidComponents = [];
    public IReadOnlyCollection<HwidComponent> HwidComponents => _hwidComponents.AsReadOnly();

    /// <summary>Attaches one protected component to its owning hardware fingerprint without duplicate kinds.</summary>
    public void AddHardwareComponent(HwidComponent component)
    {
        ArgumentNullException.ThrowIfNull(component);
        if (Kind != BanFingerprintKind.Hwid || component.BanFingerprintId != Id ||
            _hwidComponents.Any(current => current.Id == component.Id || current.Kind == component.Kind))
            throw new ArgumentException("A distinct component of this hardware fingerprint is required.",
                nameof(component));
        _hwidComponents.Add(component);
    }
}
