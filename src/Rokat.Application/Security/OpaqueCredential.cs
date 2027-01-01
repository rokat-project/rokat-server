namespace Rokat.Application.Security;

/// <summary>Stores selector and verifier material while constructing an opaque credential.</summary>
internal readonly record struct OpaqueCredential(string Selector, string VerifierHash)
{
    private const int SelectorBytes = 16;
    private const int VerifierBytes = 32;

    public static OpaqueCredential Create(ITokenGenerator generator, ITokenDigest hasher, out string value)
    {
        var selector = generator.GenerateBase64Url(SelectorBytes);
        var verifier = generator.GenerateBase64Url(VerifierBytes);
        value = $"{selector}.{verifier}";
        return new OpaqueCredential(selector, hasher.Hash(verifier));
    }

    public static (string Selector, string Verifier) Parse(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ConnectionSecurityException($"The {parameterName} format is invalid.", "InvalidRequest");
        var separator = value.IndexOf('.');
        if (separator <= 0 || separator == value.Length - 1 || value.IndexOf('.', separator + 1) >= 0)
            throw new ConnectionSecurityException($"The {parameterName} format is invalid.", "InvalidRequest");
        return (value[..separator], value[(separator + 1)..]);
    }
}
