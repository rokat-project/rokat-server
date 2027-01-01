using System.Buffers;
using System.Security.Cryptography;
using Rokat.Application.Files;
using Rokat.Domain.Files;

namespace Rokat.Infrastructure.Files;

/// <summary>Stores immutable file objects below one private root with atomic promotion and quota reservations.</summary>
public sealed class LocalFileBlobStore : IFileBlobStore, IDisposable
{
    private readonly string _uploads;
    private readonly string _objects;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, long> _reservations = new();
    private readonly Dictionary<Guid, WriteGate> _writeGates = new();
    private readonly HashSet<string> _writingKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _temporaryWrites = new(StringComparer.Ordinal);
    private readonly TemporaryFileCleanup _temporaryCleanup;
    private readonly Dictionary<string, int> _readers = new(StringComparer.Ordinal);
    private IEnumerator<FileInfo>? _objectEntries;
    private long _usedBytes;
    private FileStorageLimits _limits;

    public LocalFileBlobStore(string rootDirectory, long maximumFileSizeBytes = 104_857_600,
        long quotaBytes = 10_737_418_240)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _limits = new FileStorageLimits(maximumFileSizeBytes, quotaBytes);
        var root = Path.GetFullPath(rootDirectory);
        EnsureDirectory(root);
        _uploads = Path.Combine(root, "uploads");
        _objects = Path.Combine(root, "objects");
        var previews = Path.Combine(root, "previews");
        var temporary = Path.Combine(root, "tmp");
        EnsureDirectory(_uploads);
        EnsureDirectory(_objects);
        EnsureDirectory(previews);
        EnsureDirectory(temporary);
        _temporaryCleanup = new TemporaryFileCleanup(_uploads, "*.part", IsPromotionTemporaryName);
        _usedBytes = new DirectoryInfo(_objects).EnumerateFiles("*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        })
            .Select(file => file.Length)
            .Sum();
    }

    public long MaximumFileSizeBytes => _limits.MaximumFileSizeBytes;
    public long QuotaBytes => _limits.QuotaBytes;

    /// <summary>Removes expired interrupted copies while preserving every active prepared write.</summary>
    public int CleanupTemporaryFiles(DateTimeOffset cutoff)
    {
        lock (_gate)
        {
            return _temporaryCleanup.DeleteOld(cutoff, name => !_temporaryWrites.Contains(name));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _temporaryCleanup.Dispose();
            Interlocked.Exchange(ref _objectEntries, null)?.Dispose();
        }
    }

    /// <summary>Scans bounded metadata for exact immutable object paths without traversing linked or foreign directories.</summary>
    public OwnedObjectScan ScanOwnedObjects(int maximumEntries = 200)
    {
        if (maximumEntries is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(maximumEntries));
        lock (_gate)
        {
            if (FileStorageIo.IsReparsePoint(_objects)) throw new IOException("The object storage root is linked.");
            _objectEntries ??= new DirectoryInfo(_objects).EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = 2,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false
            }).GetEnumerator();
            var entries = new List<OwnedFileObject>();
            try
            {
                for (var scanned = 0; scanned < maximumEntries; scanned++)
                {
                    if (!_objectEntries.MoveNext())
                    {
                        Interlocked.Exchange(ref _objectEntries, null)?.Dispose();
                        return new OwnedObjectScan(entries, true);
                    }

                    var file = _objectEntries.Current;
                    if (!IsCanonicalObjectPath(file)) continue;
                    var snapshot = ReadOwnedObject(file.Name);
                    if (snapshot is not null) entries.Add(snapshot);
                }

                return new OwnedObjectScan(entries, false);
            }
            catch
            {
                Interlocked.Exchange(ref _objectEntries, null)?.Dispose();
                throw;
            }
        }
    }

    /// <summary>Rechecks immutable bytes without following file or parent directory links.</summary>
    public OwnedFileObject? ReadOwnedObject(string storageKey)
    {
        lock (_gate)
        {
            var path = ObjectPath(storageKey);
            try
            {
                var file = new FileInfo(path);
                if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) return null;
                return new OwnedFileObject(storageKey, file.Length,
                    DateTimeOffset.FromUnixTimeMilliseconds(new DateTimeOffset(file.LastWriteTimeUtc)
                        .ToUnixTimeMilliseconds()));
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
        }
    }

    /// <summary>Deletes only unchanged orphan bytes after the caller rechecked durable ownership under the reference lease.</summary>
    public OrphanObjectDeletion DeleteObservedOrphan(OwnedFileObject observed)
    {
        lock (_gate)
        {
            var path = ObjectPath(observed.StorageKey);
            if (_readers.ContainsKey(path) || _writingKeys.Contains(observed.StorageKey))
                return OrphanObjectDeletion.Busy;
            var current = ReadOwnedObject(observed.StorageKey);
            if (current is null) return OrphanObjectDeletion.Missing;
            if (current.Size != observed.Size || current.LastWriteAt != observed.LastWriteAt)
                return OrphanObjectDeletion.Changed;
            File.Delete(path);
            _usedBytes = Math.Max(0, _usedBytes - current.Size);
            return OrphanObjectDeletion.Deleted;
        }
    }

    private bool IsCanonicalObjectPath(FileInfo file)
    {
        var key = file.Name;
        if (key.Length != 64 || key.Any(x => !char.IsAsciiHexDigitLower(x))) return false;
        var relative = Path.GetRelativePath(_objects, file.FullName);
        return string.Equals(relative, Path.Combine(key[..2], key.Substring(2, 2), key), StringComparison.Ordinal);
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

    public void UpdateLimits(long maximumFileSizeBytes, long quotaBytes)
    {
        var limits = new FileStorageLimits(maximumFileSizeBytes, quotaBytes);
        lock (_gate)
        {
            _limits = limits;
        }
    }

    public void RestoreReservations(IReadOnlyCollection<FileStorageReservation> persistedReservations)
    {
        ArgumentNullException.ThrowIfNull(persistedReservations);
        lock (_gate)
        {
            _reservations.Clear();
            foreach (var reservation in persistedReservations)
            {
                if (reservation.UploadId == Guid.Empty || reservation.Bytes <= 0) continue;
                _reservations[reservation.UploadId] = reservation.Bytes;
            }
        }
    }

    public ValueTask<FileStorageReservation> ReserveAsync(Guid uploadId, long expectedLength,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (uploadId == Guid.Empty) throw new ArgumentException("An upload identity is required.", nameof(uploadId));
        lock (_gate)
        {
            ReserveCore(uploadId, expectedLength);
            return ValueTask.FromResult(new FileStorageReservation(uploadId, _reservations[uploadId]));
        }
    }

    public ValueTask ReleaseReservationAsync(Guid uploadId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (uploadId == Guid.Empty) return ValueTask.CompletedTask;
        lock (_gate)
        {
            _reservations.Remove(uploadId);
        }

        return ValueTask.CompletedTask;
    }

    public async Task<StoredFile> StoreAsync(Guid fileId, Guid uploadId, Stream content, long expectedLength,
        CancellationToken cancellationToken = default)
    {
        await using var prepared = await PrepareAsync(fileId, uploadId, content, expectedLength, cancellationToken);
        return await prepared.CommitAsync(cancellationToken);
    }

    public async Task<IPreparedFile> PrepareAsync(Guid fileId, Guid uploadId, Stream content, long expectedLength,
        CancellationToken cancellationToken = default)
    {
        if (fileId == Guid.Empty) throw new ArgumentException("A file identity is required.", nameof(fileId));
        ArgumentNullException.ThrowIfNull(content);
        ValidateLength(expectedLength);
        cancellationToken.ThrowIfCancellationRequested();
        if (uploadId == Guid.Empty) throw new ArgumentException("An upload identity is required.", nameof(uploadId));
        var writeLease = await EnterWriteAsync(fileId, cancellationToken);
        var existingReservation = false;
        var temporary = Path.Combine(_uploads, $"{uploadId:N}.{Guid.NewGuid():N}.part");
        var prepared = false;
        try
        {
            var destination = ObjectPath(FileStorageKey.FromFileId(fileId));
            var existingObject = File.Exists(destination);
            lock (_gate)
            {
                existingReservation = _reservations.ContainsKey(uploadId);
                ReserveCore(uploadId, expectedLength, existingObject);
                _temporaryWrites.Add(Path.GetFileName(temporary));
            }

            string hash;
            long length;
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             128 * 1024,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            using (var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
                length = 0;
                try
                {
                    while (true)
                    {
                        var read = await content.ReadAsync(buffer.AsMemory(0, 128 * 1024), cancellationToken);
                        if (read == 0) break;
                        length = checked(length + read);
                        if (length > expectedLength || length > MaximumFileSizeBytes)
                            throw new InvalidDataException(
                                "The uploaded content exceeds its declared length or the file limit.");
                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        digest.AppendData(buffer, 0, read);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                if (length != expectedLength)
                    throw new InvalidDataException("The uploaded content length does not match its declaration.");
                // Only a complete, flushed temporary file can be promoted. Avoid forcing every 128 KiB write to disk.
                await output.FlushAsync(cancellationToken);
                output.Flush(flushToDisk: true);
                hash = Convert.ToHexString(digest.GetHashAndReset()).ToLowerInvariant();
            }

            var key = FileStorageKey.FromFileId(fileId);
            destination = ObjectPath(key);
            EnsureDirectory(Path.GetDirectoryName(destination)!);
            // The object lease keeps the compared bytes unchanged until publication.
            if (File.Exists(destination))
                if (new FileInfo(destination).Length != length ||
                    await ComputeSha256Async(destination, cancellationToken) != hash)
                    throw new IOException("A storage key collision contains different bytes.");

            prepared = true;
            return new PreparedFile(this, writeLease, uploadId, temporary, destination,
                new StoredFile(key, length, hash), existingReservation);
        }
        finally
        {
            if (!prepared)
            {
                FileStorageIo.TryDelete(temporary);
                lock (_gate)
                {
                    _temporaryWrites.Remove(Path.GetFileName(temporary));
                }

                // Keep durable reservations for retries; release only this call's reservation.
                if (!existingReservation) await ReleaseReservationAsync(uploadId, CancellationToken.None);
                writeLease.Dispose();
            }
        }
    }

    public Task<Stream> OpenReadAsync(string storageKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = ObjectPath(storageKey);
        lock (_gate)
        {
            if (!File.Exists(path) || FileStorageIo.IsReparsePoint(path))
                throw new FileNotFoundException("The file object was not found.");
            Stream stream = new ReadLeaseStream(path, () => ReleaseReader(path));
            _readers[path] = _readers.GetValueOrDefault(path) + 1;
            return Task.FromResult(stream);
        }
    }

    public Task<bool> DeleteAsync(string storageKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = ObjectPath(storageKey);
        lock (_gate)
        {
            // Keep the path available while FFmpeg or another reader holds a lease.
            if (_readers.ContainsKey(path) || _writingKeys.Contains(storageKey.ToLowerInvariant()))
                throw new IOException("The file object is in use.");
            if (!File.Exists(path) || FileStorageIo.IsReparsePoint(path)) return Task.FromResult(false);
            var size = new FileInfo(path).Length;
            File.Delete(path);
            _usedBytes = Math.Max(0, _usedBytes - size);
            return Task.FromResult(true);
        }
    }

    private void ValidateLength(long length)
    {
        _limits.RequireLength(length);
    }

    private void ReserveCore(Guid uploadId, long expectedLength, bool existingObject = false)
    {
        ValidateLength(expectedLength);
        if (_reservations.TryGetValue(uploadId, out var reserved))
        {
            if (reserved != expectedLength)
                throw new ArgumentException("The upload length does not match its quota reservation.",
                    nameof(expectedLength));
            return;
        }

        var available = existingObject
            ? long.MaxValue
            : _limits.AvailableBytes(_usedBytes, _reservations.Values.Sum());
        if (expectedLength > available) throw new FileStorageQuotaExceededException(expectedLength, available);
        _reservations.Add(uploadId, expectedLength);
    }

    private string ObjectPath(string storageKey)
    {
        if (string.IsNullOrWhiteSpace(storageKey) || storageKey.Length != 64 ||
            storageKey.Any(value => !Uri.IsHexDigit(value)))
            throw new ArgumentException("The storage key is invalid.", nameof(storageKey));
        var normalized = storageKey.ToLowerInvariant();
        var shard1 = Path.Combine(_objects, normalized[..2]);
        var shard2 = Path.Combine(shard1, normalized.Substring(2, 2));
        if (FileStorageIo.IsReparsePoint(_objects) || FileStorageIo.IsReparsePoint(shard1) ||
            FileStorageIo.IsReparsePoint(shard2))
            throw new IOException("File storage cannot traverse a reparse-point directory.");
        var path = Path.GetFullPath(Path.Combine(shard2, normalized));
        return !IsWithinRoot(path, _objects)
            ? throw new InvalidOperationException("The storage path escaped its root.")
            : path;
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, 128 * 1024), cancellationToken)) != 0)
                digest.AppendData(buffer, 0, read);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return Convert.ToHexString(digest.GetHashAndReset()).ToLowerInvariant();
    }

    private async Task<IDisposable> EnterWriteAsync(Guid fileId, CancellationToken cancellationToken)
    {
        WriteGate entry;
        lock (_gate)
        {
            if (!_writeGates.TryGetValue(fileId, out entry!))
            {
                _writeGates.Add(fileId, entry = new WriteGate());
                _writingKeys.Add(FileStorageKey.FromFileId(fileId));
            }

            entry.References++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken);
            return new WriteLease(() => ReleaseWrite(fileId, entry, true));
        }
        catch
        {
            ReleaseWrite(fileId, entry, false);
            throw;
        }
    }

    private void ReleaseWrite(Guid fileId, WriteGate entry, bool acquired)
    {
        lock (_gate)
        {
            if (acquired) entry.Semaphore.Release();
            if (--entry.References != 0) return;
            _writeGates.Remove(fileId);
            _writingKeys.Remove(FileStorageKey.FromFileId(fileId));
            entry.Semaphore.Dispose();
        }
    }

    private void ReleaseReader(string path)
    {
        lock (_gate)
        {
            if (_readers[path] == 1) _readers.Remove(path);
            else _readers[path]--;
        }
    }

    /// <summary>Retains only active writers and their waiters for one immutable object identity.</summary>
    private sealed class WriteGate
    {
        internal SemaphoreSlim Semaphore { get; } = new(1, 1);
        internal int References;
    }

    /// <summary>Releases a per-object writer lease exactly once.</summary>
    private sealed class WriteLease(Action release) : IDisposable
    {
        private Action? _remaining = release;

        public void Dispose()
        {
            Interlocked.Exchange(ref _remaining, null)?.Invoke();
        }
    }

    /// <summary>Publishes already prepared bytes and cleans up abandoned preparation without hashing under global locks.</summary>
    private sealed class PreparedFile(
        LocalFileBlobStore owner,
        IDisposable writeLease,
        Guid uploadId,
        string temporary,
        string destination,
        StoredFile file,
        bool existingReservation) : IPreparedFile
    {
        private bool _committed;
        private int _disposed;

        public Task<StoredFile> CommitAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            lock (owner._gate)
            {
                if (_committed) return Task.FromResult(file);
                if (!owner._reservations.ContainsKey(uploadId))
                    throw new InvalidOperationException("The upload reservation is no longer active.");
                owner.ValidateLength(file.Size);
                if (!File.Exists(destination))
                {
                    var next = checked(owner._usedBytes + file.Size);
                    if (next > owner.QuotaBytes) throw new FileStorageQuotaExceededException(file.Size, 0);
                    File.Move(temporary, destination);
                    owner._usedBytes = next;
                }
                else
                {
                    FileStorageIo.TryDelete(temporary);
                }

                owner._reservations.Remove(uploadId);
                _committed = true;
                return Task.FromResult(file);
            }
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
            try
            {
                if (!_committed)
                {
                    FileStorageIo.TryDelete(temporary);
                    if (!existingReservation)
                        lock (owner._gate)
                        {
                            owner._reservations.Remove(uploadId);
                        }
                }
            }
            finally
            {
                lock (owner._gate)
                {
                    owner._temporaryWrites.Remove(Path.GetFileName(temporary));
                }

                writeLease.Dispose();
            }

            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Keeps an immutable object path alive for readers and decoders until the stream is closed.</summary>
    private sealed class ReadLeaseStream(string path, Action release)
        : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan)
    {
        private Action? _remaining = release;

        protected override void Dispose(bool disposing)
        {
            try
            {
                base.Dispose(disposing);
            }
            finally
            {
                Interlocked.Exchange(ref _remaining, null)?.Invoke();
            }
        }

        public override async ValueTask DisposeAsync()
        {
            try
            {
                await base.DisposeAsync();
            }
            finally
            {
                Interlocked.Exchange(ref _remaining, null)?.Invoke();
            }
        }
    }

    private static bool IsWithinRoot(string path, string parent)
    {
        var normalizedPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var normalizedParent =
            Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return normalizedPath.StartsWith(normalizedParent, StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsureDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (FileStorageIo.IsReparsePoint(path))
            throw new IOException("File storage cannot use a reparse-point directory.");
    }

    private static bool IsPromotionTemporaryName(string name)
    {
        return name.Length == 70 && name[32] == '.' &&
               name.EndsWith(".part", StringComparison.Ordinal) &&
               Guid.TryParseExact(name.AsSpan(0, 32), "N", out _) &&
               Guid.TryParseExact(name.AsSpan(33, 32), "N", out _);
    }
}
