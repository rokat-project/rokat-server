using System.Text;
using Rokat.Infrastructure.Files;

namespace Rokat.Infrastructure.Security;

/// <summary>Persists the temporary first-connect password privately until the server has a creator.</summary>
public sealed class SetupPasswordFileStore : IDisposable
{
    public const int PasswordByteLength = 24;
    private readonly string _directory;
    private readonly Lock _temporaryGate = new();
    private readonly HashSet<string> _temporaryWrites = new(StringComparer.Ordinal);
    private readonly TemporaryFileCleanup _temporaryCleanup;

    public SetupPasswordFileStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        _temporaryCleanup = new TemporaryFileCleanup(_directory, ".setup-password.*.tmp", name =>
            name.Length == 52 && name.StartsWith(".setup-password.", StringComparison.Ordinal) &&
            name.EndsWith(".tmp", StringComparison.Ordinal) && Guid.TryParseExact(name.AsSpan(16, 32), "N", out _));
    }

    /// <summary>Reclaims only expired interrupted setup-password writes without touching the current credential.</summary>
    public int CleanupTemporaryFiles(DateTimeOffset cutoff)
    {
        lock (_temporaryGate)
        {
            return _temporaryCleanup.DeleteOld(cutoff, name => !_temporaryWrites.Contains(name));
        }
    }

    public void Dispose()
    {
        _temporaryCleanup.Dispose();
    }

    public string FilePath => Path.Combine(_directory, "setup-password");

    public static bool IsValidPassword(string password)
    {
        return password.Length == 32 &&
               password.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
    }

    public async Task<string?> ReadAsync(CancellationToken cancellationToken = default)
    {
        return !File.Exists(FilePath)
            ? null
            : (await File.ReadAllTextAsync(FilePath, cancellationToken)).Trim();
    }

    public async Task WriteNewAsync(string password, CancellationToken cancellationToken = default)
    {
        if (!IsValidPassword(password))
            throw new ArgumentException("The setup password has an invalid format.", nameof(password));
        Directory.CreateDirectory(_directory);
        var temporary = Path.Combine(_directory, $".setup-password.{Guid.NewGuid():N}.tmp");
        lock (_temporaryGate)
        {
            _temporaryWrites.Add(Path.GetFileName(temporary));
        }

        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var output = new FileStream(temporary, options))
            {
                await output.WriteAsync(Encoding.UTF8.GetBytes(password + Environment.NewLine), cancellationToken);
                await output.FlushAsync(cancellationToken);
                output.Flush(true);
            }

            File.Move(temporary, FilePath, false);
        }
        finally
        {
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            finally
            {
                lock (_temporaryGate)
                {
                    _temporaryWrites.Remove(Path.GetFileName(temporary));
                }
            }
        }
    }

    public Task DeleteAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        File.Delete(FilePath);
        return Task.CompletedTask;
    }
}
