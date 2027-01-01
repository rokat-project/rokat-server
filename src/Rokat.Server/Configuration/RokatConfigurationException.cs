namespace Rokat.Server.Configuration;

/// <summary>Identifies an invalid configuration section using developer-authored diagnostics without configured values.</summary>
public sealed class RokatConfigurationException(
    string setting,
    string diagnosticCode,
    string safeDetail,
    Exception? innerException = null) : InvalidOperationException(safeDetail, innerException)
{
    public string Setting { get; } = setting;
    public string DiagnosticCode { get; } = diagnosticCode;
}
