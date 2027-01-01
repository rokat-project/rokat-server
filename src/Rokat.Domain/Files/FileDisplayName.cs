namespace Rokat.Domain.Files;

/// <summary>Normalizes file and folder names and rejects path components and control characters.</summary>
public static class FileDisplayName
{
    public static string Normalize(string value, int maximumLength = 255)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var name = value.Trim();
        if (name.Length > maximumLength || name is "." or ".." || name.Contains('/') || name.Contains('\\') ||
            name.Any(char.IsControl))
            throw new ArgumentException("The file or folder name is invalid.", nameof(value));
        return name;
    }
}
