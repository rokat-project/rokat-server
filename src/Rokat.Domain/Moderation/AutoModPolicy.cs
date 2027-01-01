using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Rokat.Domain.Moderation;

public enum AutoModTrigger
{
    CustomKeywords = 1,
    SimpleSpam = 2,
    Mentions = 3
}

public enum AutoModActionKind
{
    BlockMessage = 1,
    Alert = 2,
    Timeout = 3
}

public sealed record AutoModAction(
    AutoModActionKind Kind,
    string? PublicExplanation = null,
    Guid? AlertChannelId = null,
    int? TimeoutSeconds = null);

public sealed record AutoModSpamOptions(
    bool RepeatedText = true,
    int RepeatedTextCount = 3,
    int RepeatedTextWindowSeconds = 30,
    bool Frequency = true,
    int FrequencyCount = 7,
    int FrequencyWindowSeconds = 5,
    bool CrossChannel = true,
    int CrossChannelCount = 4,
    int CrossChannelWindowSeconds = 60,
    bool RepeatedCharacters = true,
    int RepeatedCharactersCount = 50,
    bool Links = true,
    int LinkLimit = 10);

public sealed record AutoModMentionOptions(
    int MentionLimit = 5,
    bool BlockAll = false,
    bool DetectSeries = false,
    int SeriesLimit = 20,
    int SeriesWindowSeconds = 30);

public sealed record AutoModDefinition(
    string Name,
    AutoModTrigger Trigger,
    IReadOnlyList<string> Keywords,
    IReadOnlyList<string> RegexPatterns,
    IReadOnlyList<string> AllowList,
    IReadOnlyList<Guid> ExemptRoleIds,
    IReadOnlyList<Guid> ExemptChannelIds,
    IReadOnlyList<AutoModAction> Actions,
    AutoModSpamOptions? Spam = null,
    AutoModMentionOptions? Mentions = null);

public sealed record AutoModMatch(string Reason, int? Start = null, int? Length = null);

public sealed record AutoModAttemptFacts(
    int RepeatedTextAttempts = 0,
    int PublicationAttempts = 0,
    int DistinctScopes = 0,
    int SeriesUniqueMentions = 0);

/// <summary>Reports a rule validation failure without including submitted content in diagnostic messages.</summary>
public sealed class AutoModRuleException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Validates and evaluates deterministic content rules with bounded, non-backtracking regular expressions.</summary>
public static partial class AutoModPolicy
{
    private const int MaximumMatches = 100;
    private const int MaximumCachedRegexPatterns = 128;
    private static readonly Lock RegexCacheGate = new();
    private static readonly Dictionary<string, Regex> CachedRegexPatterns = new(StringComparer.Ordinal);
    private static readonly Queue<string> CachedRegexOrder = new();
    private static readonly Regex Links = new(@"https?://[^\s<>]+", RegexOptions.IgnoreCase |
                                                                    RegexOptions.CultureInvariant |
                                                                    RegexOptions.NonBacktracking,
        TimeSpan.FromMilliseconds(10));

    public static AutoModDefinition Validate(AutoModDefinition definition)
    {
        Require(!string.IsNullOrWhiteSpace(definition.Name) && Count(definition.Name) <= 100,
            "The rule name must contain 1–100 Unicode characters.");
        Require(Enum.IsDefined(definition.Trigger), "The trigger type is invalid.");
        if (definition.Keywords is null || definition.RegexPatterns is null || definition.AllowList is null ||
            definition.ExemptRoleIds is null || definition.ExemptChannelIds is null || definition.Actions is null)
            throw new AutoModRuleException("AutoModInvalid", "The rule lists are required.");
        if (definition.Actions.Any(a => a is null))
            throw new AutoModRuleException("AutoModInvalid", "The rule action is invalid.");
        Require(definition.ExemptRoleIds.Count <= 20 && definition.ExemptChannelIds.Count <= 50 &&
                definition.ExemptRoleIds.All(x => x != Guid.Empty) &&
                definition.ExemptChannelIds.All(x => x != Guid.Empty), "The exemptions are invalid.");
        Require(definition.Actions.Count is > 0 and <= 3 &&
                definition.Actions.Select(a => a.Kind).Distinct().Count() == definition.Actions.Count,
            "Select distinct rule actions.");
        foreach (var action in definition.Actions)
        {
            Require(Enum.IsDefined(action.Kind), "The rule action is invalid.");
            Require(action.PublicExplanation is null || Count(action.PublicExplanation) <= 150,
                "The public explanation is too long.");
            Require(action.Kind != AutoModActionKind.Alert || (action.AlertChannelId is { } id && id != Guid.Empty),
                "An alert channel is required.");
            Require(action.Kind != AutoModActionKind.Timeout || action.TimeoutSeconds is >= 1 and <= 2419200,
                "The timeout duration must be between one second and 28 days.");
        }

        if (definition.Trigger == AutoModTrigger.CustomKeywords)
        {
            Require(definition.Keywords.Count <= 1000 && definition.RegexPatterns.Count <= 10 &&
                    definition.AllowList.Count <= 100 &&
                    definition.Keywords.Count + definition.RegexPatterns.Count > 0,
                "The keyword rule limits are exceeded or the rule is empty.");
            foreach (var pattern in definition.Keywords.Concat(definition.AllowList))
            {
                Require(!string.IsNullOrWhiteSpace(pattern) && Count(pattern) <= 60, "A keyword is empty or too long.");
                var inner = pattern.Trim('*');
                Require(inner.Length > 0 && !inner.Contains('*'), "Wildcards are only permitted at keyword edges.");
                Require(Fingerprint(inner).Length > 0, "A keyword must contain searchable characters.");
            }

            for (var index = 0; index < definition.RegexPatterns.Count; index++)
            {
                var pattern = definition.RegexPatterns[index];
                Require(!string.IsNullOrEmpty(pattern) && Count(pattern) <= 260,
                    $"Regex line {index + 1} is too long or empty.");
                try
                {
                    foreach (Match flags in InlineFlagsRegex().Matches(pattern))
                        if (flags.Groups[1].Value.Any(c => c is not ('i' or 'm' or 's' or '-')))
                            throw new ArgumentException("Unsupported regular expression flags.");
                    _ = Compile(pattern);
                }
                catch (Exception e) when (e is ArgumentException or NotSupportedException)
                {
                    throw new AutoModRuleException("AutoModRegexInvalid",
                        $"Regex line {index + 1} uses invalid or unsupported syntax.");
                }
            }
        }
        else
        {
            Require(definition.Keywords.Count == 0 && definition.RegexPatterns.Count == 0 &&
                    definition.AllowList.Count == 0, "Keyword lists belong to custom keyword rules.");
        }

        AutoModSpamOptions? spam = null;
        AutoModMentionOptions? mentions = null;
        switch (definition)
        {
            case { Trigger: AutoModTrigger.SimpleSpam }:
                spam = definition.Spam ?? new AutoModSpamOptions();
                Require(spam.RepeatedText || spam.Frequency || spam.CrossChannel || spam.RepeatedCharacters || spam.Links,
                    "Enable at least one spam signal.");
                Require(InRange(spam.RepeatedTextCount, 2, 1000) && InRange(spam.FrequencyCount, 2, 1000) &&
                        InRange(spam.CrossChannelCount, 2, 1000) && InRange(spam.RepeatedCharactersCount, 10, 1000) &&
                        InRange(spam.LinkLimit, 1, 100) && InRange(spam.RepeatedTextWindowSeconds, 1, 3600) &&
                        InRange(spam.FrequencyWindowSeconds, 1, 3600) && InRange(spam.CrossChannelWindowSeconds, 1, 3600),
                    "The spam thresholds are invalid.");
                break;
            case { Trigger: AutoModTrigger.Mentions }:
                mentions = definition.Mentions ?? new AutoModMentionOptions();
                Require(InRange(mentions.MentionLimit, 1, 50) && InRange(mentions.SeriesLimit, 2, 1000) &&
                        InRange(mentions.SeriesWindowSeconds, 1, 3600), "The mention thresholds are invalid.");
                break;
        }

        return definition with
        {
            Name = definition.Name.Trim(),
            Keywords = (string[])[.. definition.Keywords.Distinct(StringComparer.OrdinalIgnoreCase)],
            RegexPatterns = (string[])[.. definition.RegexPatterns.Distinct(StringComparer.Ordinal)],
            AllowList = (string[])[.. definition.AllowList.Distinct(StringComparer.OrdinalIgnoreCase)],
            ExemptRoleIds = (Guid[])[.. definition.ExemptRoleIds.Distinct()],
            ExemptChannelIds = (Guid[])[.. definition.ExemptChannelIds.Distinct()],
            Spam = spam,
            Mentions = mentions
        };

        static void Require(bool valid, string message)
        {
            if (!valid) throw new AutoModRuleException("AutoModInvalid", message);
        }
    }

    public static IReadOnlyList<AutoModMatch> Evaluate(AutoModDefinition rule, string content,
        AutoModAttemptFacts facts, int uniqueMentions, bool mentionsAll)
    {
        var watch = Stopwatch.StartNew();
        var result = new List<AutoModMatch>();
        switch (rule)
        {
            case { Trigger: AutoModTrigger.CustomKeywords }:
                EvaluateKeywords(rule, content, watch, result);
                break;
            case { Trigger: AutoModTrigger.SimpleSpam }:
                var spam = rule.Spam ?? new AutoModSpamOptions();
                if (spam.RepeatedText && facts.RepeatedTextAttempts >= spam.RepeatedTextCount)
                    result.Add(new AutoModMatch("RepeatedText"));
                if (spam.Frequency && facts.PublicationAttempts >= spam.FrequencyCount) result.Add(new AutoModMatch("Frequency"));
                if (spam.CrossChannel && facts.DistinctScopes >= spam.CrossChannelCount)
                    result.Add(new AutoModMatch("CrossChannel"));
                if (spam.RepeatedCharacters && LongestRun(content) >= spam.RepeatedCharactersCount)
                    result.Add(new AutoModMatch("RepeatedCharacters"));
                if (spam.Links && Links.Count(content) > spam.LinkLimit) result.Add(new AutoModMatch("Links"));
                break;
            default:
                var mentions = rule.Mentions ?? new AutoModMentionOptions();
                if (uniqueMentions > mentions.MentionLimit) result.Add(new AutoModMatch("MentionLimit"));
                if (mentions.BlockAll && mentionsAll) result.Add(new AutoModMatch("MassMention"));
                if (mentions.DetectSeries && facts.SeriesUniqueMentions > mentions.SeriesLimit)
                    result.Add(new AutoModMatch("MentionSeries"));
                break;
        }

        Budget(watch);
        return (AutoModMatch[])[.. result];
    }

    private static void EvaluateKeywords(AutoModDefinition rule, string content, Stopwatch watch, List<AutoModMatch> result)
    {
        var normalized = Normalize(content, includeOffsets: true);
        var allowed = new List<Span>();
        foreach (var exception in rule.AllowList)
        {
            foreach (var span in Find(normalized.Text, exception))
            {
                if (allowed.Count >= 100000) throw new TimeoutException("AutoMod match capacity exceeded.");
                allowed.Add(span);
                if (allowed.Count % 128 == 0) Budget(watch);
            }

            Budget(watch);
        }

        ReadOnlySpan<Span> ranges = CollectionsMarshal.AsSpan(allowed);
        var inspected = 0;
        foreach (var word in rule.Keywords)
        {
            foreach (var span in Find(normalized.Text, word))
            {
                if (++inspected % 128 == 0) Budget(watch);
                if (IsAllowed(ranges, span.Start, span.End)) continue;
                var start = normalized.Starts[span.Start];
                var end = normalized.Ends[span.End - 1];
                result.Add(new AutoModMatch("Keyword", start, end - start));
                if (result.Count >= MaximumMatches) break;
            }

            Budget(watch);
            if (result.Count >= MaximumMatches) break;
        }

        var raw = content.Replace("\r\n", "\n").Replace('\r', '\n');
        // Only collapsing CRLF changes the original offsets.
        var offsetsChanged = raw.Length != content.Length;
        foreach (var pattern in rule.RegexPatterns)
        {
            if (result.Count >= MaximumMatches) break;
            foreach (var match in GetCachedRegex(pattern).EnumerateMatches(raw))
            {
                if (++inspected % 128 == 0) Budget(watch);
                if (match.Length == 0) continue;
                var start = offsetsChanged ? OriginalOffset(content, match.Index) : match.Index;
                var matchEnd = match.Index + match.Length;
                var end = offsetsChanged ? OriginalOffset(content, matchEnd) : matchEnd;
                if (!ranges.IsEmpty && IsAllowedRegexMatch(normalized, ranges, start, end)) continue;
                result.Add(new AutoModMatch("Regex", start, end - start));
                if (result.Count >= MaximumMatches) break;
            }

            Budget(watch);
        }
    }

    public static string Fingerprint(string content)
    {
        return Normalize(content, includeOffsets: false).Text;
    }

    private static bool InRange(int value, int minimum, int maximum)
    {
        return value >= minimum && value <= maximum;
    }

    private static int Count(string value)
    {
        return value.EnumerateRunes().Count();
    }

    private static Regex Compile(string pattern)
    {
        return new Regex(pattern, RegexOptions.NonBacktracking |
                                  RegexOptions.IgnoreCase |
                                  RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(10));
    }

    private static Regex GetCachedRegex(string pattern)
    {
        lock (RegexCacheGate)
        {
            if (CachedRegexPatterns.TryGetValue(pattern, out var cached)) return cached;
            var regex = Compile(pattern);
            if (CachedRegexPatterns.Count == MaximumCachedRegexPatterns)
                CachedRegexPatterns.Remove(CachedRegexOrder.Dequeue());
            CachedRegexPatterns.Add(pattern, regex);
            CachedRegexOrder.Enqueue(pattern);
            return regex;
        }
    }

    private static void Budget(Stopwatch watch)
    {
        if (watch.ElapsedMilliseconds > 100) throw new TimeoutException("AutoMod analysis exceeded its budget.");
    }

    private static int OriginalOffset(string text, int normalizedOffset)
    {
        var n = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (n >= normalizedOffset) return i;
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            n++;
        }

        return text.Length;
    }

    private static bool IsAllowedRegexMatch(NormalizedText text, ReadOnlySpan<Span> allowed, int start, int end)
    {
        var normalizedStart = FindOffsetBoundary(text.Starts, start, afterEqual: false);
        if (normalizedStart == text.Starts.Length) return false;
        var normalizedEnd = FindOffsetBoundary(text.Ends, end, afterEqual: true);
        return IsAllowed(allowed, normalizedStart, normalizedEnd);
    }

    private static bool IsAllowed(ReadOnlySpan<Span> allowed, int start, int end)
    {
        foreach (var span in allowed)
            if (span.Start <= start && span.End >= end) return true;
        return false;
    }

    // Offsets are ordered, and one original grapheme can produce several equal offsets.
    private static int FindOffsetBoundary(int[] offsets, int target, bool afterEqual)
    {
        var first = 0;
        var last = offsets.Length;
        while (first < last)
        {
            var middle = first + (last - first) / 2;
            if (offsets[middle] < target || (afterEqual && offsets[middle] == target))
                first = middle + 1;
            else
                last = middle;
        }

        return first;
    }

    private static int LongestRun(string text)
    {
        var elements = StringInfo.GetTextElementEnumerator(text);
        var previous = "";
        var run = 0;
        var longest = 0;
        while (elements.MoveNext())
        {
            var current = elements.GetTextElement();
            run = current == previous ? run + 1 : 1;
            previous = current;
            longest = Math.Max(run, longest);
        }

        return longest;
    }

    private sealed record NormalizedText(string Text, int[] Starts, int[] Ends);

    private static NormalizedText Normalize(string source, bool includeOffsets)
    {
        var text = new StringBuilder();
        var starts = includeOffsets ? new List<int>() : null;
        var ends = includeOffsets ? new List<int>() : null;
        var elements = StringInfo.GetTextElementEnumerator(source);
        while (elements.MoveNext())
        {
            var start = elements.ElementIndex;
            var value = elements.GetTextElement();
            foreach (var rune in value.Normalize(NormalizationForm.FormKC).AsSpan().EnumerateRunes())
            {
                if (rune.Value is 0x200B or 0x200C or 0x200D or 0x2060 or 0xFEFF) continue;
                var item = Rune.IsWhiteSpace(rune) ? " " : Rune.ToUpperInvariant(rune).ToString();
                if (item == " " && (text.Length == 0 || text[^1] == ' '))
                {
                    if (ends is { Count: > 0 }) ends[^1] = start + value.Length;
                    continue;
                }

                text.Append(item);
                if (starts is null || ends is null) continue;
                for (var i = 0; i < item.Length; i++)
                {
                    starts.Add(start);
                    ends.Add(start + value.Length);
                }
            }
        }

        var length = text.Length > 0 && text[^1] == ' ' ? text.Length - 1 : text.Length;
        return new NormalizedText(text.ToString(0, length),
            starts is null ? [] : [.. CollectionsMarshal.AsSpan(starts)[..length]],
            ends is null ? [] : [.. CollectionsMarshal.AsSpan(ends)[..length]]);
    }

    [GeneratedRegex(@"\(\?([a-zA-Z-]+)(?::|\))")]
    private static partial Regex InlineFlagsRegex();

    private readonly record struct Span(int Start, int End);

    private static IEnumerable<Span> Find(string text, string pattern)
    {
        var prefix = pattern.StartsWith('*');
        var suffix = pattern.EndsWith('*');
        var value = Fingerprint(pattern.Trim('*'));
        if (value.Length == 0) yield break;
        var offset = 0;
        while (offset <= text.Length - value.Length)
        {
            var index = text.IndexOf(value, offset, StringComparison.Ordinal);
            if (index < 0) yield break;
            var end = index + value.Length;
            if ((prefix || index == 0 || !Word(text, index - 1)) &&
                (suffix || end == text.Length || !Word(text, end))) yield return new Span(index, end);
            offset = index + Math.Max(value.Length, 1);
        }
    }

    private static bool Word(string text, int index)
    {
        if (char.IsLowSurrogate(text[index]) && index > 0) index--;
        var rune = Rune.GetRuneAt(text, index);
        return Rune.IsLetterOrDigit(rune) || rune.Value == '_' || Rune.GetUnicodeCategory(rune) is
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
    }
}
