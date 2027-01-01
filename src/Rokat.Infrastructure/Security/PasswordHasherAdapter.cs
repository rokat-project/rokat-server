using Microsoft.AspNetCore.Identity;
using Rokat.Application.Security;

namespace Rokat.Infrastructure.Security;

/// <summary>Uses ASP.NET Core's unchanged PBKDF2 password policy for human-entered server passwords.</summary>
public sealed class PasswordHasherAdapter : ISecretHasher
{
    private readonly PasswordHasher<SecretHashSubject> _hasher = new();

    public string Hash(string secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        return _hasher.HashPassword(new SecretHashSubject(), secret);
    }

    public bool Verify(string secret, string hash)
    {
        if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(hash)) return false;
        return _hasher.VerifyHashedPassword(new SecretHashSubject(), hash, secret) != PasswordVerificationResult.Failed;
    }
}

/// <summary>Marker subject used to scope password hasher operations without persisting a user object.</summary>
public sealed class SecretHashSubject;
