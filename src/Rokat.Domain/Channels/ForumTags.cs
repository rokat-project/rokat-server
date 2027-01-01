using System.Text.Json;

namespace Rokat.Domain.Channels;

/// <summary>Normalizes and bounds the administrator's suggestions and the tags chosen by topic authors.</summary>
public static class ForumTags
{
    public const int MaximumAvailableTags = 20;
    public const int MaximumPostTags = 5;
    private const int MaximumTagLength = 32;

    public static IReadOnlyList<string> Normalize(IReadOnlyList<string>? tags, int maximumCount)
    {
        if (tags is null) return (string[])[];
        var result = new List<string>(Math.Min(tags.Count, maximumCount));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in tags)
        {
            if (string.IsNullOrWhiteSpace(source) || source.Length > MaximumTagLength * 8)
                throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage, "A forum tag is invalid.");
            var tag = string.Join(' ', source.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (tag.EnumerateRunes().Count() > MaximumTagLength || tag.Any(char.IsControl))
                throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage,
                    "A single-line forum tag of at most 32 characters is required.");
            if (!seen.Add(tag)) continue;

            if (result.Count == maximumCount)
                throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage, "There are too many forum tags.");
            result.Add(tag);
        }

        return result.AsReadOnly();
    }

    public static IReadOnlyList<string> Read(string json)
    {
        return Array.AsReadOnly(JsonSerializer.Deserialize<string[]>(json) ?? []);
    }

    public static string Serialize(IReadOnlyList<string> tags)
    {
        return JsonSerializer.Serialize(tags);
    }

    public static string SearchKey(string tag)
    {
        return "\n" + tag.ToUpperInvariant() + "\n";
    }

    public static string SearchIndex(IReadOnlyList<string> tags)
    {
        return tags.Count == 0 ? string.Empty : "\n" + string.Join('\n', tags.Select(x => x.ToUpperInvariant())) + "\n";
    }
}
