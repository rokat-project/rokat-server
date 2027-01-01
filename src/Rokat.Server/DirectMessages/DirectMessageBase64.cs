namespace Rokat.Server.DirectMessages;

/// <summary>Validates canonical, unpadded Base64 fields in direct-message requests.</summary>
internal static class DirectMessageBase64
{
    public static bool IsCanonical(string? value, int? exactLength = null)
    {
        if (string.IsNullOrEmpty(value)) return false;

        var remainder = value.Length % 4;
        if (remainder == 1) return false;
        var decodedLength = value.Length / 4 * 3 + (remainder == 0 ? 0 : remainder - 1);
        if (exactLength.HasValue && decodedLength != exactLength.Value) return false;

        var last = 0;
        foreach (var character in value)
        {
            last = character switch
            {
                >= 'A' and <= 'Z' => character - 'A',
                >= 'a' and <= 'z' => character - 'a' + 26,
                >= '0' and <= '9' => character - '0' + 52,
                '+' or '-' => 62,
                '/' or '_' => 63,
                _ => -1
            };
            if (last < 0) return false;
        }

        // A partial group uses only the high bits of its final character.
        return remainder switch
        {
            2 => (last & 0b1111) == 0,
            3 => (last & 0b11) == 0,
            _ => true
        };
    }
}
