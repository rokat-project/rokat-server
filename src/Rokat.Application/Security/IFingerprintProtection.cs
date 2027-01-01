namespace Rokat.Application.Security;

/// <summary>Protects fingerprint values for administrative display and deterministic matching.</summary>
public interface IFingerprintProtection
{
    string ProtectForDisplay(string value);
    string UnprotectForDisplay(string protectedValue);
    string ComputeIndex(string value);
}
