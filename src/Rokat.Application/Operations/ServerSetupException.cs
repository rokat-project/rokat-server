namespace Rokat.Application.Operations;

/// <summary>Describes safe, stable failures from the initial server setup workflow.</summary>
public sealed class ServerSetupException(string code, string? fieldPath = null)
    : Exception("The requested server setup operation could not be completed.")
{
    public string Code { get; } = code;
    public string? FieldPath { get; } = fieldPath;
}
