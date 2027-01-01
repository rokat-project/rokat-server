using System.Text.Json;

namespace Rokat.Server.Catalog;

/// <summary>Converts catalog validation codes to safe operator-facing explanations.</summary>
internal static class CatalogValidationFeedback
{
    internal static (string Field, string Reason) Describe(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return ("listing", "Invalid listing data.");
            var root = document.RootElement;
            var field = root.TryGetProperty("field", out var fieldValue) && fieldValue.ValueKind == JsonValueKind.String
                ? fieldValue.GetString() : null;
            var code = root.TryGetProperty("error", out var codeValue) && codeValue.ValueKind == JsonValueKind.String
                ? codeValue.GetString() : null;
            var safeField = field switch
            {
                "name" or "description" or "categories" or "tags" or "languages" or "address" or
                "memberCount" or "onlineCount" or "removeIcon" or "expectedRevision" or "icon" => field,
                _ => "listing"
            };
            var reason = code switch
            {
                "choose_1_to_3_categories" => "Choose one to three categories supported by the catalog.",
                "invalid_english_tags" => "Use up to five English tags, 2–24 letters, digits or hyphens each.",
                "public_origin_required" => "Set a public HTTP(S) server origin.",
                "invalid_field" => "Check the field value and its allowed limits.",
                _ => "Check the listing fields and catalog configuration."
            };
            return (safeField, reason);
        }
        catch (JsonException) { return ("listing", "Invalid listing data."); }
    }
}
