namespace Rokat.Domain.Security;

/// <summary>Validates non-empty direct-message key values against their maximum character length.</summary>
internal static class DirectMessageKeyValidation
{
    /// <summary>Returns a key value after validating its content and maximum length.</summary>
    internal static string Required(string value, int maximumLength)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value.Length, maximumLength, nameof(value));
        return value;
    }
}
