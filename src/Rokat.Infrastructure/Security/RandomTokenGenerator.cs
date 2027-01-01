using System.Buffers.Text;
using System.Security.Cryptography;
using Rokat.Application.Security;

namespace Rokat.Infrastructure.Security;

/// <summary>Generates cryptographically random Base64URL tokens for opaque credentials.</summary>
public sealed class RandomTokenGenerator : ITokenGenerator
{
    public string GenerateBase64Url(int byteLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteLength);
        return Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(byteLength));
    }
}
