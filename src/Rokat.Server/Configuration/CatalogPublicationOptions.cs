using Rokat.Catalog.Catalog;

namespace Rokat.Server.Configuration;

/// <summary>Only the catalog origin belongs to the host. Publication is controlled by the creator in Network.</summary>
public sealed class CatalogDestinationOptions
{
    public string Url { get; set; } = "https://rokat.net";
}

/// <summary>Validates the current database selection without mutating the saved, possibly incomplete draft.</summary>
internal sealed class CatalogPublicationOptions
{
    public bool Enabled { get; set; }
    public bool PasswordRequired { get; set; }
    public string Url { get; set; } = string.Empty;
    public string Categories { get; set; } = string.Empty;
    public string Tags { get; set; } = string.Empty;
    public string Language { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    internal string[] CategoryIds { get; private set; } = [];
    internal string[] TagIds { get; private set; } = [];

    public void Validate()
    {
        if (!Uri.TryCreate(Url, UriKind.Absolute, out var address) ||
            !ServerAddressPolicy.IsValidHttpOrigin(address))
            throw new ArgumentException("The catalog URL must be a public HTTP(S) origin.");
        if (address.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("The catalog URL must use HTTPS.");
        var categories = Split(Categories);
        if (categories.Length is < 1 or > 3 || categories.Distinct(StringComparer.Ordinal).Count() != categories.Length ||
            categories.Any(category => !CatalogCategories.Servers.Contains(category)))
            throw new ArgumentException($"Choose one to three distinct server categories: {string.Join(", ", CatalogCategories.Servers)}.");
        var tags = Split(Tags).Select(tag => tag.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray();
        if (tags.Length > 5 || tags.Any(tag => tag.Length is < 2 or > 24 ||
                                              tag.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-')))
            throw new ArgumentException("Choose up to five English tags of 2 to 24 letters, digits or hyphens.");
        var language = Language?.Trim() ?? string.Empty;
        if (language.Length is < 2 or > 3 || language.Any(character => character is < 'a' or > 'z'))
            throw new ArgumentException("Specify a lowercase two- or three-letter community language.");
        var description = Description?.Trim() ?? string.Empty;
        if (description.EnumerateRunes().Count() is < 1 or > 200 || description.Any(char.IsControl))
            throw new ArgumentException("Specify a plain catalog description of up to 200 Unicode characters.");
        Url = address.GetLeftPart(UriPartial.Authority);
        CategoryIds = categories;
        TagIds = tags;
        Language = language;
        Description = description;
    }

    private static string[] Split(string? value) =>
        (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
