using System.Security.Cryptography;
using System.Text;

namespace Rokat.Server.Configuration;

/// <summary>Persists media credentials and publishes only the SFU credentials to its shared runtime directory.</summary>
internal sealed class ComposeMediaSecrets
{
    private const string KeysFile = "compose-media-keys";
    private const string SfuFile = "sfu-credentials";
    private const int KeyBytes = 36;
    private const int MaximumSharedBytes = 16384;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;
    private const UnixFileMode OtherPermissions = UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
        UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private ComposeMediaSecrets(string apiSecret, string sfuToken, string turnSecret)
    {
        ApiSecret = apiSecret;
        SfuToken = sfuToken;
        TurnSecret = turnSecret;
    }

    public string ApiSecret { get; }
    public string SfuToken { get; }
    public string TurnSecret { get; }

    public static ComposeMediaSecrets LoadOrCreate(string secretDirectory, string? apiSecret = null,
        string? sfuToken = null, string? turnSecret = null)
    {
        ValidateOverride(apiSecret, false);
        ValidateOverride(sfuToken, true);
        ValidateOverride(turnSecret, false);
        try
        {
            CreatePrivateDirectory(secretDirectory);
            var path = Path.Combine(secretDirectory, KeysFile);
            if (!ExistsWithoutLink(path)) InitializeKeys(path);

            var generated = ReadKeys(path);
            var result = new ComposeMediaSecrets(
                string.IsNullOrEmpty(apiSecret) ? generated[0] : apiSecret,
                string.IsNullOrEmpty(sfuToken) ? generated[1] : sfuToken,
                string.IsNullOrEmpty(turnSecret) ? generated[2] : turnSecret);
            if (result.ApiSecret == result.SfuToken || result.ApiSecret == result.TurnSecret ||
                result.SfuToken == result.TurnSecret)
                throw new InvalidOperationException("Use independent credentials for each media service.");
            if ((long)Utf8.GetByteCount(result.SfuToken) + Utf8.GetByteCount(result.TurnSecret) + 2 > MaximumSharedBytes)
                throw new InvalidOperationException("The configured SFU credentials exceed the shared payload limit.");
            return result;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException)
        {
            throw new InvalidOperationException("The persisted Compose media credentials could not be opened or created.");
        }
    }

    public void Publish(string runtimeDirectory) =>
        PublishFile(runtimeDirectory, SfuFile, SfuToken + "\n" + TurnSecret + "\n");

    internal static void PublishFile(string runtimeDirectory, string name, string contents)
    {
        try
        {
            // The runtime volume is provisioned by Compose. Never publish the signing key here.
            if (!Directory.Exists(runtimeDirectory) || IsLink(runtimeDirectory))
                throw new IOException();
            var path = Path.Combine(runtimeDirectory, name);
            _ = ExistsWithoutLink(path);
            WriteFile(path, contents, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException)
        {
            throw new InvalidOperationException("The SFU credentials could not be published to the runtime volume.");
        }
    }

    private static void ValidateOverride(string? value, bool token)
    {
        if (string.IsNullOrEmpty(value)) return;
        try
        {
            // The gateway sends the token in an HTTP Authorization header.
            if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) || Utf8.GetByteCount(value) < 32 ||
                token && value.Any(character => character is < '!' or > '~'))
                throw new InvalidOperationException("A configured Compose media credential is invalid.");
        }
        catch (EncoderFallbackException)
        {
            throw new InvalidOperationException("A configured Compose media credential is invalid.");
        }
    }

    private static void CreatePrivateDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, PrivateDirectory);
        if (IsLink(path)) throw new IOException();
    }

    private static void InitializeKeys(string path)
    {
        // Serialize first creation across processes sharing this volume. A no-overwrite
        // move alone can race with another Unix writer between its check and rename.
        var lockPath = path + ".lock";
        _ = ExistsWithoutLink(lockPath);
        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateFile;
        var deadline = Environment.TickCount64 + 3000;
        FileStream lease;
        while (true)
        {
            try
            {
                lease = new FileStream(lockPath, options);
                break;
            }
            catch (IOException error) when ((error.HResult & 0xffff) is 11 or 32 or 33 &&
                                            Environment.TickCount64 < deadline)
            {
                if (ExistsWithoutLink(path)) return;
                Thread.Sleep(20);
            }
        }

        using (lease)
        {
            if (ExistsWithoutLink(path)) return;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            while (keys.Count < 3) keys.Add(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(KeyBytes)));
            WriteFile(path, string.Join('\n', keys) + "\n", overwrite: false);
        }
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool ExistsWithoutLink(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) throw new IOException();
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    private static string[] ReadKeys(string path)
    {
        if (!ExistsWithoutLink(path)) throw new IOException();
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & OtherPermissions) != 0)
            throw new IOException();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != 3 * (KeyBytes * 2 + 1)) throw new IOException();
        using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false);
        var content = reader.ReadToEnd();
        var keys = content.Split('\n');
        if (keys.Length != 4 || keys[3].Length != 0 ||
            keys.Take(3).Any(key => key.Length != KeyBytes * 2 || !key.All(Uri.IsHexDigit)) ||
            keys.Take(3).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 3)
            throw new IOException();
        return keys;
    }

    private static void WriteFile(string path, string contents, bool overwrite)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateFile;
            using (var stream = new FileStream(temporary, options))
            {
                var bytes = Utf8.GetBytes(contents);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
