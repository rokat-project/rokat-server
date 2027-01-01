using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Rokat.Application.Security;

namespace Rokat.Infrastructure.Security;

/// <summary>Verifies versioned HMAC-SHA256 token digests with fixed-time equality and explicit generation admission.</summary>
public sealed class HmacTokenDigest(TokenDigestKeyStore keys) : ITokenDigest
{
    private const string Prefix = "hmac-sha256-v1.";
    private const int KeyIdLength = 32;
    private const int DigestLength = 32;
    private static readonly SearchValues<char> HexCharacters = SearchValues.Create("0123456789ABCDEFabcdef");

    public string Hash(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        var id = keys.CurrentId;
        return Prefix + id + "." +
               Convert.ToHexString(HMACSHA256.HashData(keys.FindKey(id)!, Encoding.UTF8.GetBytes(token)));
    }

    public bool Verify(string token, string digest)
    {
        return VerifyCore(token, digest, false);
    }

    public bool VerifyPersistent(string token, string digest)
    {
        return VerifyCore(token, digest, true);
    }

    public bool IsCurrent(string digest)
    {
        if (!HasDigestShape(digest)) return false;
        var id = digest.AsSpan(Prefix.Length, KeyIdLength);
        return Guid.TryParseExact(id, "N", out _) &&
               !digest.AsSpan(Prefix.Length + KeyIdLength + 1).ContainsAnyExcept(HexCharacters) &&
               id.SequenceEqual(keys.CurrentId.AsSpan());
    }

    private bool VerifyCore(string token, string digest, bool allowRetired)
    {
        if (string.IsNullOrWhiteSpace(token) || !TryParse(digest, out var id, out var expected)) return false;
        if (!allowRetired && id != keys.CurrentId) return false;
        var key = keys.FindKey(id);
        if (key is null) return false;
        Span<byte> actual = stackalloc byte[DigestLength];
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(token), actual);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static bool TryParse(string? digest, out string id, out byte[] expected)
    {
        id = string.Empty;
        expected = [];
        if (!HasDigestShape(digest)) return false;
        id = digest.Substring(Prefix.Length, KeyIdLength);
        if (!Guid.TryParseExact(id, "N", out _)) return false;
        try
        {
            expected = Convert.FromHexString(digest.AsSpan(Prefix.Length + KeyIdLength + 1));
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool HasDigestShape([NotNullWhen(true)] string? digest) =>
        digest is not null && digest.Length == Prefix.Length + KeyIdLength + 1 + DigestLength * 2 &&
        digest.StartsWith(Prefix, StringComparison.Ordinal) && digest[Prefix.Length + KeyIdLength] == '.';
}
