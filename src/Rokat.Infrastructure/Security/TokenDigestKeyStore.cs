using System.Security.Cryptography;
using System.Text.Json;

namespace Rokat.Infrastructure.Security;

/// <summary>Atomically persists token HMAC generations and retains old keys solely for durable profile recovery.</summary>
public sealed class TokenDigestKeyStore
{
    private const int KeyLength = 32;
    private KeyRing? _ring;

    public TokenDigestKeyStore(string secretDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secretDirectory);
        FilePath = Path.Combine(Path.GetFullPath(secretDirectory), "token-digest.keys");
        if (File.Exists(FilePath)) _ring = Load();
    }

    public string FilePath { get; }
    public string CurrentId => RequireRing().CurrentId;

    /// <summary>Excludes local rotation commands and other API processes for the full server lifetime.</summary>
    public IAsyncDisposable AcquireServerLifetimeLock()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var path = FilePath + ".lifecycle.lock";
        var options = new FileStreamOptions
        { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        FileStream handle;
        try
        {
            handle = new FileStream(path, options);
        }
        catch (IOException exception) when ((exception.HResult & 0xffff) is 11 or 32 or 33)
        {
            throw new TokenCredentialVolumeInUseException(exception);
        }

        try
        {
            try
            {
                using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                throw new InvalidOperationException("The secret volume does not provide exclusive lifecycle locking.");
            }
            catch (IOException exception) when ((exception.HResult & 0xffff) is 11 or 32 or 33)
            {
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Creates a key only while initializing an empty credential database under the owner-token lock.</summary>
    public void EnsureInitialized(bool allowCreate)
    {
        if (File.Exists(FilePath))
        {
            _ring = Load();
            return;
        }

        if (!allowCreate)
            throw new InvalidOperationException(
                "The persisted token digest key is missing. Restore the secret volume.");
        var key = NewKey();
        var created = new KeyRing(key.Id, [key]);
        Write(created, false);
        _ring = created;
    }

    /// <summary>Publishes a new active generation before database recovery; callers hold the owner-token rotation lock.</summary>
    public void Rotate()
    {
        EnsureInitialized(false);
        var key = NewKey();
        var replacement = new KeyRing(key.Id, [.. RequireRing().Keys, key]);
        Write(replacement, true);
        _ring = replacement;
    }

    public byte[]? FindKey(string id)
    {
        return RequireRing().Keys.FirstOrDefault(key => key.Id == id)?.Value;
    }

    private KeyRing RequireRing()
    {
        return _ring ?? throw new InvalidOperationException("Token digest keys have not been initialized.");
    }

    private static KeyMaterial NewKey()
    {
        return new KeyMaterial(Guid.NewGuid().ToString("N"), RandomNumberGenerator.GetBytes(KeyLength));
    }

    private KeyRing Load()
    {
        try
        {
            var loaded = JsonSerializer.Deserialize<KeyRing>(File.ReadAllText(FilePath));
            if (loaded is not { Keys.Length: > 0 }
                || loaded.Keys.Any(key =>
                    key is null || !Guid.TryParseExact(key.Id, "N", out _) || key.Value?.Length != KeyLength)
                || loaded.Keys.Select(key => key.Id).Distinct(StringComparer.Ordinal).Count() != loaded.Keys.Length
                || loaded.Keys.All(key => key.Id != loaded.CurrentId))
                throw new InvalidOperationException("The persisted token digest key ring is invalid.");
            return loaded;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("The persisted token digest key ring cannot be opened.", exception);
        }
    }

    private void Write(KeyRing value, bool overwrite)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temporary = FilePath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions
            { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                JsonSerializer.Serialize(stream, value);
                stream.Flush(true);
            }

            File.Move(temporary, FilePath, overwrite);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private sealed record KeyRing(string CurrentId, KeyMaterial[] Keys);

    private sealed record KeyMaterial(string Id, byte[] Value);
}
