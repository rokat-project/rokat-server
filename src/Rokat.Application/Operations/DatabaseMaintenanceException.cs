namespace Rokat.Application.Operations;

/// <summary>Reports safe maintenance failures without leaking provider diagnostics or database paths.</summary>
public sealed class DatabaseMaintenanceException(string code, string phase = "Maintenance", int? providerCode = null)
    : Exception("Database maintenance could not complete.")
{
    public string Code { get; } = code;
    public string Phase { get; } = phase;
    public int? ProviderCode { get; } = providerCode;
}
