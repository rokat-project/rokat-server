using System.Globalization;

namespace Rokat.Domain.Channels;

/// <summary>Recognizes profile, role and all mentions while excluding addresses and incomplete name boundaries.</summary>
public static class MessageMentionPolicy
{
    /// <summary>Skips addresses and incomplete prefixes before loading the member and role directory.</summary>
    public static bool HasCandidate(string content) => NextCandidate(content, 0) >= 0;

    private static int NextCandidate(string content, int start)
    {
        for (var index = content.IndexOf('@', start); index >= 0 && index + 1 < content.Length;
             index = content.IndexOf('@', index + 1))
            if ((index == 0 || !IsPrefixContinuation(content[index - 1])) && !IsInsideAddress(content, index))
                return index;
        return -1;
    }

    /// <summary>Returns each longest whole-name match in source order, including repeated names.</summary>
    public static IReadOnlyList<(int Offset, string Name)> FindMentions(string content, IReadOnlyList<string> names)
    {
        var index = NextCandidate(content, 0);
        if (index < 0 || names.Count == 0) return [];
        var candidates = names.Where(name => !string.IsNullOrWhiteSpace(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lookup = candidates.GetAlternateLookup<ReadOnlySpan<char>>();
        var lengths = candidates.Select(name => name.Length).Distinct().OrderDescending().ToArray();
        var result = new List<(int Offset, string Name)>();
        for (; index >= 0; index = NextCandidate(content, index + 1))
        {
            // Probe only distinct name lengths, preserving the longest whole match and its original casing.
            var nameStart = index + 1;
            foreach (var length in lengths)
            {
                var end = nameStart + length;
                if (end > content.Length || !HasEndingBoundary(content, end) ||
                    !lookup.TryGetValue(content.AsSpan(nameStart, length), out var name)) continue;
                result.Add((index, name));
                index = end - 1;
                break;
            }
        }

        return result;
    }

    /// <summary>Links only unique profile names. Permissions must never disambiguate a shared name.</summary>
    public static IReadOnlyList<MessageProfileMention> BindProfiles(
        IReadOnlyList<(int Offset, string Name)> matches,
        IEnumerable<(string Name, Guid Id)> profiles, IEnumerable<string> roleNames,
        IReadOnlySet<Guid> readers, MessageMentionAllowance? allowance)
    {
        if (matches.Count == 0) return [];
        var reserved = roleNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        reserved.Add("all");
        var unique = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, id) in profiles)
        {
            if (reserved.Contains(name)) continue;
            if (!unique.TryAdd(name, id)) unique[name] = Guid.Empty;
        }

        var references = new List<MessageProfileMention>();
        foreach (var (offset, name) in matches)
        {
            if (unique.TryGetValue(name, out var id) && id != Guid.Empty && readers.Contains(id) &&
                (allowance?.AllowsProfile(id) ?? true))
                references.Add(new MessageProfileMention(offset, name.Length + 1, id));
        }

        return references;
    }

    private static bool IsInsideAddress(string content, int mentionIndex)
    {
        var tokenStart = mentionIndex;
        while (tokenStart > 0 && !char.IsWhiteSpace(content[tokenStart - 1]) &&
               content[tokenStart - 1] is not '<' and not '>') tokenStart--;
        var prefix = content.AsSpan(tokenStart, mentionIndex - tokenStart);
        var separator = prefix.LastIndexOf("://", StringComparison.Ordinal);
        if (separator > 0 && IsSchemeCharacter(prefix[separator - 1]))
        {
            var schemeStart = separator - 1;
            while (schemeStart > 0 && IsSchemeCharacter(prefix[schemeStart - 1])) schemeStart--;
            if (char.IsAsciiLetter(prefix[schemeStart])) return true;
        }

        var www = prefix.IndexOf("www.", StringComparison.OrdinalIgnoreCase);
        if (www >= 0 && (www == 0 || !IsNameContinuation(prefix[www - 1]))) return true;

        var localStart = mentionIndex;
        if (localStart > tokenStart && content[localStart - 1] == '"')
        {
            localStart -= 2;
            while (localStart >= 0 && content[localStart] != '"') localStart--;
            if (localStart < 0) return false;
        }
        else
        {
            while (localStart > tokenStart && IsEmailLocalCharacter(content[localStart - 1])) localStart--;
            if (localStart == mentionIndex) return false;
        }

        var domainStart = mentionIndex + 1;
        var domainEnd = domainStart;
        while (domainEnd < content.Length &&
               (char.IsLetterOrDigit(content[domainEnd]) || content[domainEnd] is '.' or '-')) domainEnd++;
        var domain = content.AsSpan(domainStart, domainEnd - domainStart).TrimEnd('.');
        return domain.Length > 0 && char.IsLetterOrDigit(domain[0]) && char.IsLetterOrDigit(domain[^1]) &&
               domain.Contains('.');
    }

    private static bool IsSchemeCharacter(char value)
    {
        return char.IsAsciiLetterOrDigit(value) || value is '+' or '-' or '.';
    }

    private static bool IsEmailLocalCharacter(char value)
    {
        return char.IsLetterOrDigit(value) || value is '.' or '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or
            '-' or '/' or '=' or '?' or '^' or '_' or '`' or '{' or '|' or '}' or '~';
    }

    private static bool HasEndingBoundary(string content, int index)
    {
        return index == content.Length || (!IsNameContinuation(content[index]) &&
                                           !(content[index] == '.' && index + 1 < content.Length &&
                                             IsNameContinuation(content[index + 1])));
    }

    private static bool IsPrefixContinuation(char value)
    {
        return IsNameContinuation(value) || value is '.' or '/' or '\\';
    }

    private static bool IsNameContinuation(char value)
    {
        return char.IsLetterOrDigit(value) || value is '_' or '-' or '@' ||
               char.GetUnicodeCategory(value) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
                   or UnicodeCategory.EnclosingMark;
    }
}
