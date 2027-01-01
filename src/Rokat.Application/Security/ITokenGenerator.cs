namespace Rokat.Application.Security;

/// <summary>Generates cryptographically random credentials encoded as Base64URL strings.</summary>
public interface ITokenGenerator
{
    string GenerateBase64Url(int byteLength);
}
