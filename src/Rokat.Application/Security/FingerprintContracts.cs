using System.Collections.ObjectModel;

namespace Rokat.Application.Security;

public enum HardwareComponentKind
{
    Unknown = 0,
    BiosUuid = 1,
    BaseboardSerial = 2,
    TpmId = 4,
    CpuId = 6,
    PhysicalDiskSerial = 8,
    MemorySerial = 10
}

/// <summary>Adapts a server hardware value to the shared component names and kinds.</summary>
public sealed record HardwareComponent(HardwareComponentKind Kind, string? Value)
{
    public HardwareComponentKind Kind { get; } = Kind;
    public string? Value { get; } = Value;
    public string WireName => HardwareFingerprintPolicy.WireName((Rokat.Contracts.Security.HardwareComponentKind)Kind);
}

/// <summary>Groups server observations and converts validated transport data through the shared hardware policy.</summary>
public sealed record HardwareFingerprint
{
    public HardwarePlatform Platform { get; init; } = HardwarePlatform.Unknown;

    public HardwareFingerprint(IEnumerable<HardwareComponent>? components)
    {
        Components =
            new ReadOnlyCollection<HardwareComponent>((List<HardwareComponent>)[.. (components ?? []).Where(component => component is not null)]);
    }

    public HardwareFingerprint(params HardwareComponent[] components) : this((IEnumerable<HardwareComponent>)components)
    {
    }

    public IReadOnlyList<HardwareComponent> Components { get; }
    public static HardwareFingerprint Empty { get; } = new();

    public static HardwareFingerprint FromContract(HardwareFingerprintDto? dto)
    {
        return dto is null
            ? Empty
            : new HardwareFingerprint(
                    HardwareFingerprintPolicy.Normalize(dto.Components).Select(component =>
                        new HardwareComponent((HardwareComponentKind)component.Kind, component.Value)))
            { Platform = dto.Platform };
    }
}

/// <summary>Adapts application models to the common six-component hardware normalization.</summary>
public sealed class FingerprintCanonicalizer
{
    public HardwareFingerprint Canonicalize(HardwareFingerprint fingerprint)
    {
        return Canonicalize(fingerprint.Components) with { Platform = fingerprint.Platform };
    }

    private static HardwareFingerprint Canonicalize(IEnumerable<HardwareComponent>? components)
    {
        return new HardwareFingerprint(
            HardwareFingerprintPolicy.Normalize((components ?? []).Where(component => component is not null)
                    .Select(component => new HardwareComponentDto((Rokat.Contracts.Security.HardwareComponentKind)component.Kind,
                        component.Value ?? string.Empty)))
                .Select(component => new HardwareComponent((HardwareComponentKind)component.Kind, component.Value)));
    }
}
