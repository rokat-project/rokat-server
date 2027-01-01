using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Rokat.Application.Channels;

/// <summary>Encodes a bounded scan position tied to one trimmed query without carrying authorization state.</summary>
public static class MessageSearchCursor
{
    private const int MaximumLength = 160;

    public static string Encode(MessageSearchPosition position, string query, Guid? forumId = null)
    {
        var value = string.Create(CultureInfo.InvariantCulture,
            $"{position.CreatedAtMilliseconds};{position.MessageId:N};{QueryHash(BindQuery(query, forumId))}");
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static MessageSearchPosition? Decode(string? cursor, string query, Guid? forumId = null)
    {
        if (cursor is null) return null;
        try
        {
            if (cursor.Length is 0 or > MaximumLength ||
                cursor.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
                throw new FormatException();
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight((padded.Length + 3) / 4 * 4, '=');
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(padded)).Split(';');
            if (parts.Length != 3 ||
                !long.TryParse(parts[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var time) ||
                !Guid.TryParseExact(parts[1], "N", out var id) || id == Guid.Empty ||
                parts[2] != QueryHash(BindQuery(query, forumId)))
                throw new FormatException();
            _ = DateTimeOffset.FromUnixTimeMilliseconds(time);
            return new MessageSearchPosition(time, id);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentOutOfRangeException)
        {
            throw new TextChannelException("InvalidCursor", "The search cursor is invalid for this query.");
        }
    }

    private static string BindQuery(string query, Guid? forumId)
    {
        return forumId is { } id
            ? $"forum:{id:N}\0{query}"
            : $"global\0{query}";
    }

    private static string QueryHash(string query)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(query)));
    }
}
