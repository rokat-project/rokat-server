namespace Rokat.Domain.Security;

/// <summary>Stores one protected, indexed component of an HWID snapshot.</summary>
public sealed class HwidComponent
{
    private HwidComponent()
    {
    }

    public HwidComponent(Guid id, Guid banFingerprintId, string kind, string index, string protectedValue)
    {
        if (id == Guid.Empty) throw new ArgumentException("Component identity is required.", nameof(id));
        if (banFingerprintId == Guid.Empty)
            throw new ArgumentException("Fingerprint identity is required.", nameof(banFingerprintId));
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(index);
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedValue);
        if (kind.Length > 64 || index.Length > 128 || protectedValue.Length > 4096)
            throw new ArgumentException("Hardware component exceeds its storage bounds.");

        Id = id;
        BanFingerprintId = banFingerprintId;
        Kind = kind;
        Index = index;
        ProtectedValue = protectedValue;
    }

    public Guid Id { get; private set; }
    public Guid BanFingerprintId { get; private set; }
    public string Kind { get; private set; } = string.Empty;
    public string Index { get; private set; } = string.Empty;
    public string ProtectedValue { get; private set; } = string.Empty;
}
