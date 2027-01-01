namespace Rokat.Infrastructure.Persistence;

/// <summary>Reports whether the installed database matches the supported schema.</summary>
public sealed record DatabaseSchemaStatus(string Status, int? CurrentVersion, int TargetVersion, string Message)
{
    public const string Current = "current";

    public const string Empty = "empty";
    public const string Unsupported = "unsupported";
}
