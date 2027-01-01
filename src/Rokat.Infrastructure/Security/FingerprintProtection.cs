using System.Security.Cryptography;
using System.Text;
using Rokat.Application.Security;

namespace Rokat.Infrastructure.Security;

/// <summary>Stores an HMAC/AES key in the persistent secret directory for fingerprint protection.</summary>
public sealed class FingerprintProtection : IFingerprintProtection
{
    private const string KeyFileName = "fingerprint-protection.key";
    private const int KeyLength = 32;
    private readonly byte[] _key;

    public FingerprintProtection(string secretDirectory, string keyFileName = KeyFileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secretDirectory);
        var directory = Path.GetFullPath(secretDirectory);
        Directory.CreateDirectory(directory);
        if (Path.IsPathRooted(keyFileName) || string.IsNullOrWhiteSpace(keyFileName))
            throw new ArgumentException("The fingerprint key file name must be relative.", nameof(keyFileName));
        var path = Path.Combine(directory, keyFileName);
        _key = LoadOrCreate(path);
    }

    public string ProtectForDisplay(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var plain = Encoding.UTF8.GetBytes(value);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(_key, tag.Length);
        aes.Encrypt(nonce, plain, cipher, tag);
        var result = new byte[nonce.Length + tag.Length + cipher.Length];
        Buffer.BlockCopy(nonce, 0, result, 0, nonce.Length);
        Buffer.BlockCopy(tag, 0, result, nonce.Length, tag.Length);
        Buffer.BlockCopy(cipher, 0, result, nonce.Length + tag.Length, cipher.Length);
        return Convert.ToBase64String(result);
    }

    public string UnprotectForDisplay(string protectedValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedValue);
        byte[] payload;
        try
        {
            payload = Convert.FromBase64String(protectedValue);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException("The fingerprint protection value is invalid.", exception);
        }

        if (payload.Length < 28) throw new InvalidOperationException("The fingerprint protection value is invalid.");

        var nonce = payload[..12];
        var tag = payload[12..28];
        var cipher = payload[28..];
        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(_key, tag.Length);
            aes.Decrypt(nonce, cipher, tag, plain);
        }
        catch (CryptographicException exception)
        {
            throw new InvalidOperationException("The fingerprint protection key cannot decrypt the value.", exception);
        }

        return Encoding.UTF8.GetString(plain);
    }

    public string ComputeIndex(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var canonical = value.Trim().ToUpperInvariant();
        using var hmac = new HMACSHA256(_key);
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private static byte[] LoadOrCreate(string path)
    {
        if (!File.Exists(path))
        {
            var created = RandomNumberGenerator.GetBytes(KeyLength);
            WritePrivate(path, created);
            return created;
        }

        byte[] decoded;
        try
        {
            decoded = Convert.FromBase64String(File.ReadAllText(path).Trim());
        }
        catch (Exception exception) when (exception is FormatException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("The existing fingerprint protection key cannot be opened.", exception);
        }

        return decoded.Length != KeyLength
            ? throw new InvalidOperationException("The existing fingerprint protection key has an invalid length.")
            : decoded;
    }

    private static void WritePrivate(string path, byte[] key)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, Convert.ToBase64String(key) + Environment.NewLine, new UTF8Encoding(false));
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
