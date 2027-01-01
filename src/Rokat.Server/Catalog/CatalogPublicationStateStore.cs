using System.Security.Cryptography;
using System.Text.Json;
using Rokat.Catalog.Catalog;

namespace Rokat.Server.Catalog;

/// <summary>Atomically stores catalog credentials and explicit reactivation state in the private secret directory.</summary>
internal sealed class CatalogPublicationStateStore
{
    private readonly string _path;
    private readonly string _lockPath;
    private volatile string? _activeToken;

    internal CatalogPublicationStateStore(string secretDirectory)
    {
        var directory = Path.GetFullPath(secretDirectory);
        _path = Path.Combine(directory, "catalog-publication.json");
        _lockPath = Path.Combine(directory, "catalog-publication.lock");
    }

    internal CatalogTarget Prepare(string catalogUrl)
    {
        using var lease = AcquireLock();
        var state = Read();
        var active = state.Targets.SingleOrDefault(target =>
            string.Equals(target.Url, catalogUrl, StringComparison.OrdinalIgnoreCase));
        if (active is null)
        {
            active = new CatalogTarget(catalogUrl, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));
            Save(new CatalogState([.. state.Targets, active]));
        }
        _activeToken = active.Token;
        return active;
    }

    /// <summary>Stops proof issuance locally. No withdrawal request or delivery queue is created.</summary>
    internal void Pause(string? disabledCatalog = null)
    {
        _activeToken = null;
        if (disabledCatalog is null || !File.Exists(_path)) return;
        using var lease = AcquireLock();
        var state = Read();
        var targets = state.Targets.Select(target =>
            string.Equals(target.Url, disabledCatalog, StringComparison.OrdinalIgnoreCase)
                ? target with { DisabledLocally = true, ResubmissionRevision = null }
                : target).ToArray();
        if (!targets.SequenceEqual(state.Targets)) Save(new CatalogState(targets));
    }

    internal bool TryCreateProof(string configuredOrigin, string? challenge, out string proof)
    {
        proof = "";
        var token = _activeToken;
        var origin = CatalogOwnershipProof.CanonicalizeOrigin(configuredOrigin);
        if (token is null || origin is null || !CatalogOwnershipProof.TryNormalizeChallenge(challenge, out var nonce))
            return false;

        var key = Convert.FromHexString(token);
        try
        {
            proof = CatalogOwnershipProof.Create(origin, key, nonce);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    internal void CompletePublication(string url, string token, long? iconVersion)
    {
        using var lease = AcquireLock();
        var state = Read();
        var targets = state.Targets.Select(target => target.Url == url && target.Token == token
            ? target with { DisabledLocally = false, IconVersion = iconVersion, ResubmissionRevision = null }
            : target).ToArray();
        if (!targets.SequenceEqual(state.Targets)) Save(new CatalogState(targets));
    }

    internal void BeginResubmission(string url, string token, long revision)
    {
        using var lease = AcquireLock();
        var state = Read();
        var targets = state.Targets.Select(target => target.Url == url && target.Token == token && target.DisabledLocally
            ? target with { ResubmissionRevision = revision }
            : target).ToArray();
        if (!targets.SequenceEqual(state.Targets)) Save(new CatalogState(targets));
    }

    private FileStream AcquireLock()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (true)
        {
            try
            {
                return new FileStream(_lockPath, options);
            }
            catch (IOException exception) when (IsSharingViolation(exception) && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(50));
            }
            catch (IOException exception) when (IsSharingViolation(exception))
            {
                throw new IOException("The catalog publication state is in use.", exception);
            }
        }
    }

    private CatalogState Read()
    {
        if (!File.Exists(_path)) return new CatalogState([]);
        try
        {
            var state = JsonSerializer.Deserialize<CatalogState>(File.ReadAllText(_path));
            if (state?.Targets is null ||
                state.Targets.Any(target => target is null ||
                    !Uri.TryCreate(target.Url, UriKind.Absolute, out var address) ||
                    !ServerAddressPolicy.IsValidHttpOrigin(address) ||
                    address.Scheme != Uri.UriSchemeHttps ||
                    target.Token is not { Length: 64 } ||
                    target.Token.Any(character => !char.IsAsciiHexDigit(character))))
                throw new InvalidOperationException("The catalog publication state is invalid.");
            return state.Targets.Select(target => target.Url)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Count() != state.Targets.Length
                ? throw new InvalidOperationException("The catalog publication endpoints are duplicated.")
                : state;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("The catalog publication state could not be read.", exception);
        }
    }

    private void Save(CatalogState state)
    {
        var temporary = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                JsonSerializer.Serialize(stream, state);
                stream.Flush(true);
            }

            File.Move(temporary, _path, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static bool IsSharingViolation(IOException exception)
    {
        return (exception.HResult & 0xffff) is 11 or 32 or 33;
    }

    internal sealed record CatalogState(CatalogTarget[] Targets);

    internal sealed record CatalogTarget(string Url, string Token, bool DisabledLocally = false,
        long? IconVersion = null, long? ResubmissionRevision = null);
}
