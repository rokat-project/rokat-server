namespace Rokat.Application.Files;

/// <summary>Opaque reservation held while an upload is staged.</summary>
public sealed record FileStorageReservation(Guid UploadId, long Bytes);

/// <summary>Metadata returned after a staged stream is atomically promoted to an immutable object.</summary>
public sealed record StoredFile(string StorageKey, long Size, string Sha256);

/// <summary>Owns prepared bytes and excludes physical deletion of their object until publication is rechecked or disposed.</summary>
public interface IPreparedFile : IAsyncDisposable
{
    Task<StoredFile> CommitAsync(CancellationToken cancellationToken = default);
}

/// <summary>Abstracts durable file bytes from HTTP and application services without exposing disk paths.</summary>
public interface IFileBlobStore
{
    long MaximumFileSizeBytes { get; }
    long QuotaBytes { get; }
    long UsedBytes { get; }
    long ReservedBytes { get; }

    /// <summary>Applies limits for subsequent reservations without deleting existing objects.</summary>
    void UpdateLimits(long maximumFileSizeBytes, long quotaBytes);

    /// <summary>Rebuilds in-memory reservations from durable upload rows after a process restart.</summary>
    void RestoreReservations(IReadOnlyCollection<FileStorageReservation> reservations);

    ValueTask<FileStorageReservation> ReserveAsync(Guid uploadId, long expectedLength,
        CancellationToken cancellationToken = default);

    ValueTask ReleaseReservationAsync(Guid uploadId, CancellationToken cancellationToken = default);

    Task<StoredFile> StoreAsync(Guid fileId, Guid uploadId, Stream content, long expectedLength,
        CancellationToken cancellationToken = default);

    /// <summary>Copies and hashes bytes without publishing them; disposal removes uncommitted temporary bytes.</summary>
    Task<IPreparedFile> PrepareAsync(Guid fileId, Guid uploadId, Stream content, long expectedLength,
        CancellationToken cancellationToken = default);

    Task<Stream> OpenReadAsync(string storageKey, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(string storageKey, CancellationToken cancellationToken = default);
}

/// <summary>Signals that a new reservation would exceed the configured file quota.</summary>
public sealed class FileStorageQuotaExceededException(long requestedBytes, long availableBytes)
    : IOException(
        $"The file storage quota does not have enough space for {requestedBytes} bytes (available: {availableBytes}).")
{
    public long RequestedBytes { get; } = requestedBytes;
}
