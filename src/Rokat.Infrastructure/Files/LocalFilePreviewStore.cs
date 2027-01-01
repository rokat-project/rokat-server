using System.Buffers;
using Rokat.Application.Files;

namespace Rokat.Infrastructure.Files;

/// <summary>Stores bounded preview derivatives with an atomic process-local budget.</summary>
public sealed class LocalFilePreviewStore : IFilePreviewStore, IDisposable
{
    private readonly string _root;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, long> _reservations = new();
    private readonly HashSet<string> _temporaryWrites = new(StringComparer.Ordinal);
    private readonly TemporaryFileCleanup _temporaryCleanup;
    private long _usedBytes;
    private long _storageRevision;

    public LocalFilePreviewStore(string rootDirectory, long budgetBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentOutOfRangeException.ThrowIfNegative(budgetBytes);
        _root = Path.GetFullPath(Path.Combine(rootDirectory, "previews"));
        Directory.CreateDirectory(_root);
        if (FileStorageIo.IsReparsePoint(_root))
            throw new IOException("The preview storage root must not be a symbolic link.");
        _temporaryCleanup = new TemporaryFileCleanup(_root, "*.tmp", IsOperationTemporaryName);
        _usedBytes = Directory.EnumerateFiles(_root, "*", SearchOption.TopDirectoryOnly)
            .Where(x => !FileStorageIo.IsReparsePoint(x) && !IsOperationTemporaryName(Path.GetFileName(x)))
            .Select(x => new FileInfo(x).Length).Sum();
        BudgetBytes = budgetBytes;
    }

    public long BudgetBytes { get; }

    /// <summary>Removes only old abandoned staged previews, preserving the budget and active writers.</summary>
    public int CleanupTemporaryFiles(DateTimeOffset cutoff)
    {
        lock (_gate)
        {
            return _temporaryCleanup.DeleteOld(cutoff, name => !_temporaryWrites.Contains(name));
        }
    }

    public void Dispose()
    {
        _temporaryCleanup.Dispose();
    }

    public long UsedBytes
    {
        get
        {
            lock (_gate)
            {
                return _usedBytes;
            }
        }
    }

    public long ReservedBytes
    {
        get
        {
            lock (_gate)
            {
                return _reservations.Values.Sum();
            }
        }
    }

    public ValueTask ReserveAsync(Guid operationId, long bytes, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (operationId == Guid.Empty)
            throw new ArgumentException("A preview operation identity is required.", nameof(operationId));
        if (bytes is <= 0 or > FilePreviewLimits.MaximumAnimationBytes)
            throw new ArgumentOutOfRangeException(nameof(bytes));
        lock (_gate)
        {
            var previous = _reservations.GetValueOrDefault(operationId);
            if (previous >= bytes) return ValueTask.CompletedTask;
            var available = Math.Max(0, BudgetBytes - _usedBytes - _reservations.Values.Sum() + previous);
            if (bytes > available) throw new FileStorageQuotaExceededException(bytes, available);
            _reservations[operationId] = bytes;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask ReleaseReservationAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _reservations.Remove(operationId);
        }

        return ValueTask.CompletedTask;
    }

    public async Task<string> StoreAsync(Guid previewId, Guid operationId, Stream content, long expectedLength,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (previewId == Guid.Empty) throw new ArgumentException("A preview identity is required.", nameof(previewId));
        if (expectedLength is <= 0 or > FilePreviewLimits.MaximumAnimationBytes)
            throw new ArgumentOutOfRangeException(nameof(expectedLength));
        await ReserveAsync(operationId, expectedLength, cancellationToken);
        var key = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            .ToLowerInvariant();
        var temp = Path.Combine(_root, $".{operationId:N}.{Guid.NewGuid():N}.tmp");
        var destination = Path.Combine(_root, key);
        var committed = false;
        lock (_gate)
        {
            _temporaryWrites.Add(Path.GetFileName(temp));
        }

        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                const int bufferSize = 64 * 1024;
                var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
                long length = 0;
                try
                {
                    var chunk = buffer.AsMemory(0, bufferSize);
                    while (true)
                    {
                        var read = await content.ReadAsync(chunk, cancellationToken);
                        if (read == 0) break;
                        length = checked(length + read);
                        if (length > expectedLength)
                            throw new InvalidDataException("Preview content exceeds its declared length.");
                        await output.WriteAsync(chunk[..read], cancellationToken);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                }

                if (length != expectedLength)
                    throw new InvalidDataException("Preview content length does not match its declaration.");
                await output.FlushAsync(cancellationToken);
                output.Flush(true);
            }

            lock (_gate)
            {
                File.Move(temp, destination);
                _reservations.Remove(operationId);
                _usedBytes = checked(_usedBytes + expectedLength);
                if (_usedBytes > BudgetBytes)
                {
                    _usedBytes -= expectedLength;
                    throw new FileStorageQuotaExceededException(expectedLength, 0);
                }
                _storageRevision++;
            }

            committed = true;
            return key;
        }
        finally
        {
            lock (_gate)
            {
                _temporaryWrites.Remove(Path.GetFileName(temp));
            }

            if (!committed)
            {
                FileStorageIo.TryDelete(temp);
                FileStorageIo.TryDelete(destination);
                await ReleaseReservationAsync(operationId, CancellationToken.None);
            }
        }
    }

    public Task<Stream> OpenReadAsync(string storageKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = ValidatePath(storageKey);
        lock (_gate)
        {
            if (!File.Exists(path) || FileStorageIo.IsReparsePoint(path))
                throw new FileNotFoundException("The preview was not found.");
            // Existing readers can finish while cleanup removes the directory entry on Windows.
            Stream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return Task.FromResult(stream);
        }
    }

    public Task<bool> DeleteAsync(string storageKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = ValidatePath(storageKey);
        lock (_gate)
        {
            if (!File.Exists(path) || FileStorageIo.IsReparsePoint(path)) return Task.FromResult(false);
            var size = new FileInfo(path).Length;
            if (!TryDeleteBusyFile(path)) return Task.FromResult(false);
            _usedBytes = Math.Max(0, _usedBytes - size);
            _storageRevision++;
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlySet<string>> ReconcileAsync(IReadOnlySet<string> liveStorageKeys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(liveStorageKeys);
        var missing = new HashSet<string>(liveStorageKeys, StringComparer.Ordinal);
        long revision;
        lock (_gate) revision = _storageRevision;
        // Enumerating a large directory may take seconds. Readers only need the lock
        // for opening one file, so keep enumeration outside it.
        var paths = Directory.EnumerateFiles(_root, "*", SearchOption.TopDirectoryOnly);
        long actualBytes = 0;
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                // A concurrent publication or deletion makes this inventory stale.
                // Preserve the current accounting and retry on the next reconciliation.
                if (revision != _storageRevision) return Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
                var file = new FileInfo(path);
                if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                var key = file.Name;
                if (IsOperationTemporaryName(key)) continue;
                var size = file.Length;
                // Operator files and staged writes are outside orphan-key ownership.
                if (key.Length == 64 && key.All(Uri.IsHexDigit))
                {
                    if (!liveStorageKeys.Contains(key))
                    {
                        if (TryDeleteBusyFile(file.FullName))
                        {
                            // Only publish the final inventory. External files may never have
                            // been included in the previous byte count.
                            revision = ++_storageRevision;
                            continue;
                        }
                        // A file held by another process remains charged until a later reconciliation.
                    }

                    missing.Remove(key);
                }

                actualBytes = checked(actualBytes + size);
            }
        }

        lock (_gate)
        {
            if (revision != _storageRevision) return Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
            // A derivative may have disappeared while the process was stopped or through storage damage.
            _usedBytes = actualBytes;
        }
        return Task.FromResult<IReadOnlySet<string>>(missing);
    }

    private static bool TryDeleteBusyFile(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (IOException exception) when (OperatingSystem.IsWindows() &&
                                          (exception.HResult & 0xffff) is 32 or 33)
        {
            return false;
        }
    }

    private string ValidatePath(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length != 64 || key.Any(c => !Uri.IsHexDigit(c)))
            throw new ArgumentException("The preview storage key is invalid.", nameof(key));
        var path = Path.GetFullPath(Path.Combine(_root, key.ToLowerInvariant()));
        return path.StartsWith(_root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase)
            ? path
            : throw new InvalidOperationException("The preview path escaped its root.");
    }

    private static bool IsOperationTemporaryName(string name)
    {
        return name.Length == 70 && name[0] == '.' && name[33] == '.' &&
               name.EndsWith(".tmp", StringComparison.Ordinal) && Guid.TryParseExact(name.AsSpan(1, 32), "N", out _) &&
               Guid.TryParseExact(name.AsSpan(34, 32), "N", out _);
    }
}
