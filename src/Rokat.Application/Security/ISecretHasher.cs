namespace Rokat.Application.Security;

/// <summary>Hashes only human-entered server passwords using a deliberately expensive password KDF.</summary>
public interface ISecretHasher
{
    string Hash(string secret);
    bool Verify(string secret, string hash);
}

/// <summary>Stores keyed digests of generated credentials independently of human password hashing.</summary>
public interface ITokenDigest
{
    string Hash(string token);
    bool Verify(string token, string digest);

    /// <summary>Allows retained generations only for durable profile credentials.</summary>
    bool VerifyPersistent(string token, string digest);

    bool IsCurrent(string digest);
}
