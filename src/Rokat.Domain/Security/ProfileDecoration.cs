using System.Buffers;
using System.Text.Json;

namespace Rokat.Domain.Security;

/// <summary>Owns the bounds and safe link and crop rules of a public profile, independently of its input transport.</summary>
public static class ProfileDecoration
{
    private const int MaximumAboutMeLength = 300;
    private const int MaximumStatusLength = 80;
    private const int MaximumLinks = 5;
    private const int MaximumLinkLabelLength = 64;
    private const int MaximumLinkUrlLength = 1400;
    private const int MaximumLinksJsonLength = 8192;

    private static readonly SearchValues<char> AsciiHexDigits = SearchValues.Create("0123456789abcdefABCDEF");

    public static void Validate(string? aboutMe, string? status, string? accent, string? linksJson,
        string? avatarCropJson, string? bannerCropJson)
    {
        ValidateText(aboutMe, status);
        ValidateAccent(accent);
        if (linksJson is not null) ValidateLinks(linksJson);
        ValidateCrop(avatarCropJson);
        ValidateCrop(bannerCropJson);
    }

    private static void ValidateText(string? aboutMe, string? status)
    {
        if (aboutMe?.Length > MaximumAboutMeLength || status?.Length > MaximumStatusLength)
            throw new ArgumentException("Profile text exceeds its limit.");
    }

    private static void ValidateAccent(string? accent)
    {
        if (!string.IsNullOrEmpty(accent) &&
            (accent is not { Length: 7 } || !accent.StartsWith('#') || accent.AsSpan(1).ContainsAnyExcept(AsciiHexDigits)))
            throw new ArgumentException("Accent must be an RGB hex color.");
    }

    private static void ValidateLinks(string json)
    {
        if (json.Length > MaximumLinksJsonLength)
            throw new ArgumentException("Profile links exceed their total size limit.");
        using var document = Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array ||
            document.RootElement.GetArrayLength() > MaximumLinks)
            throw new ArgumentException("Too many profile links or invalid links format.");
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("Label", out var labelElement) || labelElement.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("Url", out var urlElement) || urlElement.ValueKind != JsonValueKind.String)
                throw new ArgumentException("A profile link must have a label and an HTTP or HTTPS address.");
            var label = labelElement.GetString()!;
            var url = urlElement.GetString()!;
            if (string.IsNullOrWhiteSpace(label) || label.Length > MaximumLinkLabelLength ||
                label.Any(char.IsControl) ||
                !IsValidLinkUrl(url))
                throw new ArgumentException("A profile link must have a label and an HTTP or HTTPS address.");
        }
    }

    /// <summary>Checks the literal HTTP(S) authority before Uri normalization; paths and queries may contain other URLs.</summary>
    private static bool IsValidLinkUrl(string url)
    {
        if (url.Length > MaximumLinkUrlLength || url.Any(char.IsControl)) return false;
        var start = url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 8 :
            url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? 7 : 0;
        if (start == 0) return false;
        var authority = url.AsSpan(start);
        var end = authority.IndexOfAny('/', '?', '#');
        if (end >= 0) authority = authority[..end];
        if (authority.IsEmpty || authority[^1] == ':') return false;
        foreach (var character in authority)
            if (char.IsWhiteSpace(character) || character is '\\' or '@') return false;

        return Uri.TryCreate(url, UriKind.Absolute, out var address) &&
               address.Scheme is "http" or "https" &&
               !string.IsNullOrWhiteSpace(address.Host) &&
               string.IsNullOrEmpty(address.UserInfo);
    }

    private static void ValidateCrop(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return;
        using var document = Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !Number(document.RootElement, "X", out var x) || !Number(document.RootElement, "Y", out var y) ||
            !Number(document.RootElement, "Scale", out var scale) || x is < 0 or > 1 || y is < 0 or > 1 ||
            scale is < 1 or > 8)
            throw new ArgumentException("Profile crop coordinates are invalid.");
    }

    private static bool Number(JsonElement element, string name, out double value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number &&
               property.TryGetDouble(out value) && double.IsFinite(value);
    }

    private static JsonDocument Parse(string json)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("Profile decoration is invalid.", exception);
        }
    }
}
