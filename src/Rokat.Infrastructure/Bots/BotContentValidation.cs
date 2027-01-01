using System.Buffers;
using System.Text.Json;
using Rokat.Domain.Bots;

namespace Rokat.Infrastructure.Bots;

/// <summary>Validates typed rich content, component actions and required permissions.</summary>
public static class BotContentValidation
{
    private static readonly SearchValues<char> ColorHexDigits = SearchValues.Create("0123456789abcdefABCDEF");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 8 };

    public static string Summary(BotMessageContentDto message)
    {
        var text = string.Join("\n", Parts(message).Where(x => !string.IsNullOrWhiteSpace(x)));
        return text.Length == 0 && (message.AttachmentIds is { Count: > 0 } ||
                                    (message.Cards ?? []).Any(x =>
                                        x.ImageFileId.HasValue || x.ThumbnailFileId.HasValue))
            ? "Вложение бота"
            : text;
    }

    private static IEnumerable<string?> Parts(BotMessageContentDto message)
    {
        yield return message.Text;
        foreach (var card in message.Cards ?? [])
        {
            yield return card.Title;
            yield return card.Description;
            foreach (var field in card.Fields ?? [])
            {
                yield return field.Name;
                yield return field.Value;
            }

            yield return card.Footer;
        }

        foreach (var row in message.Components ?? [])
            foreach (var component in row.Components)
                yield return component.Label;
    }

    public static void Validate(BotMessageContentDto message, IReadOnlyCollection<string> scopes)
    {
        if (message is null || message.Cards is { Count: > 5 } || message.Cards?.Any(x => x is null) == true ||
            message.Cards?.Sum(x => x.Fields?.Count ?? 0) > 20 || message.Cards?.Any(x => x.Fields?.Any(f =>
                f is null ||
                string.IsNullOrWhiteSpace(f.Name) || f.Name.Length > 256 || f.Value is null) == true) == true ||
            message.AttachmentIds is { Count: > 10 } ||
            message.AttachmentIds?.Any(x => x == Guid.Empty) == true ||
            message.AttachmentIds?.Distinct().Count() != message.AttachmentIds?.Count ||
            message.Components is { Count: > 5 } || message.Components?.Any(x => x is not { Components.Count: >= 1 and <= 5 } ||
                x.Components.Any(c => c is null)) == true)
            throw Invalid();
        BotMentionResolver.Validate(message.AllowedMentions, scopes.Contains(BotPermissions.MentionsSend));
        var summary = Summary(message);
        if (summary.Length > 4000) throw Invalid();
        try
        {
            if (JsonSerializer.SerializeToUtf8Bytes(message, Json).Length > 65536) throw Invalid();
        }
        catch (JsonException)
        {
            throw Invalid();
        }

        if (message.AttachmentIds?.Count > 0 && !scopes.Contains(BotPermissions.FilesWrite) &&
            !scopes.Contains(BotPermissions.FilesRead) && !scopes.Contains("files.selected")) throw Missing();
        foreach (var card in message.Cards ?? [])
            if ((card.Color is { } color && (color is not { Length: 7 } || !color.StartsWith('#') ||
                                             color.AsSpan(1).ContainsAnyExcept(ColorHexDigits))) ||
                card.ImageFileId == Guid.Empty || card.ThumbnailFileId == Guid.Empty)
                throw Invalid();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in message.Components ?? [])
        {
            if (row.Components.Any(x => x.Type != "button") && row.Components.Count != 1) throw Invalid();
            foreach (var c in row.Components)
            {
                if (string.IsNullOrWhiteSpace(c.ComponentKey) || c.ComponentKey.Length > 32 ||
                    !keys.Add(c.ComponentKey) ||
                    string.IsNullOrWhiteSpace(c.Label) || c.Label.Length > 128 || c.CallbackData?.Length > 128 ||
                    c.Type is not ("button" or "select" or "user_select" or "role_select" or "channel_select") ||
                    c.Style is not ("primary" or "secondary" or "danger" or "link") ||
                    c.MinValues < 0 ||
                    c.MaxValues < Math.Max(1, c.MinValues) || c.MaxValues > 25 || c.Options is { Count: > 25 } ||
                    c.Options?.Any(x => x is null || string.IsNullOrWhiteSpace(x.Label) || x.Label.Length > 128 ||
                                        x.Value is null or { Length: > 128 } || x.Description?.Length > 300) == true ||
                    c.Options?.Select(x => x.Value).Distinct(StringComparer.Ordinal).Count() != c.Options?.Count)
                    throw Invalid();
                BotNativeInputValidation.ValidateFilter(c.SelectionFilter);
                if (c.SelectionFilter is not null && c.Type is not ("user_select" or "role_select" or "channel_select"))
                    throw Invalid();
                if (c.Style == "link")
                {
                    if (c.Type != "button" || c.CallbackData is not null ||
                        !Uri.TryCreate(c.Url, UriKind.Absolute, out var url) || url.Scheme is not ("https" or "http") ||
                        !string.IsNullOrEmpty(url.UserInfo)) throw Invalid();
                }
                else
                {
                    if (c.Url is not null || string.IsNullOrEmpty(c.CallbackData) ||
                        (c.Type == "select" ? c.Options is not { Count: > 0 } : c.Options is not null))
                        throw Invalid();
                }
            }
        }

        if (string.IsNullOrWhiteSpace(summary) && message.AttachmentIds is not { Count: > 0 }) throw Invalid();
    }

    private static BotRuleException Invalid()
    {
        return new BotRuleException("BotContentInvalid", "The typed bot content or its declared action is invalid.");
    }

    private static BotRuleException Missing()
    {
        return new BotRuleException("BotPermissionNotGranted", "Rich content requires an approved capability.");
    }
}
