using System.Security.Cryptography;
using System.Text;

namespace Rokat.Catalog.Catalog;

/// <summary>Creates domain-separated ownership proofs bound to a canonical public server origin and fresh challenge.</summary>
internal static class CatalogOwnershipProof
{
    private const string Domain = "rokat-catalog-ownership:v1:";

    public static string? CanonicalizeOrigin(string? value)
    {
        if (!ServerAddressPolicy.TryParseExplicitOrigin(value, out var address))
            return null;

        var canonical = new UriBuilder(address)
        {
            Scheme = address.Scheme.ToLowerInvariant(),
            Host = address.IdnHost.TrimEnd('.').ToLowerInvariant(),
            Port = address.IsDefaultPort ? -1 : address.Port,
            Path = "/",
            Query = "",
            Fragment = ""
        };
        return canonical.Uri.GetLeftPart(UriPartial.Authority);
    }

    public static bool TryNormalizeChallenge(string? challenge, out byte[] nonce)
    {
        nonce = [];
        if (challenge is not { Length: 64 } ||
            challenge.Any(character => !char.IsAsciiHexDigit(character) || char.IsUpper(character)))
            return false;
        nonce = Convert.FromHexString(challenge);
        return nonce.Length == 32;
    }

    public static string Create(string origin, ReadOnlySpan<byte> publicationKey, ReadOnlySpan<byte> nonce)
    {
        if (publicationKey.Length != 32 || nonce.Length != 32)
            throw new ArgumentException("Catalog ownership key and challenge must contain 32 bytes.");

        var message = Encoding.UTF8.GetBytes(Domain + origin + ":" + Convert.ToHexStringLower(nonce));
        return Convert.ToHexStringLower(HMACSHA256.HashData(publicationKey, message));
    }
}
