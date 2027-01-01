namespace Rokat.Application.Files;

/// <summary>Contains a display derivative, or metadata for an animation served directly from its original.</summary>
public sealed record GeneratedFilePreview(
    byte[] Content,
    int Width,
    int Height,
    string ContentType = "image/png",
    bool IsAnimated = false,
    bool UsesOriginal = false)
{
    public const int Version = 6;
    public const int MaximumBytes = FilePreviewLimits.MaximumBytes;
    public const int MaximumDimension = FilePreviewLimits.MaximumDimension;
}

/// <summary>Describes verified source media before admitting its derivative to the storage budget.</summary>
public sealed record FileMediaInfo(
    int Width,
    int Height,
    string ContentType,
    bool IsAnimated = false,
    bool RequiresOptimization = false,
    int LoopCount = 0)
{
    public int OutputBudget => IsAnimated ? FilePreviewLimits.MaximumAnimationBytes : FilePreviewLimits.MaximumBytes;
}

/// <summary>Inspects media and creates bounded static or animated display assets without changing originals.</summary>
public interface IFilePreviewGenerator
{
    Task<FileMediaInfo?> InspectAsync(Stream source, CancellationToken cancellationToken = default);

    Task<GeneratedFilePreview?> GenerateAsync(Stream source, FileMediaInfo media, int maximumBytes,
        CancellationToken cancellationToken = default);
}

/// <summary>Identifies immutable media that cannot be decoded within the preview resource limits.</summary>
public sealed class FilePreviewDecodeException(string message, bool resourceLimit = false) : Exception(message)
{
    public bool ResourceLimit { get; } = resourceLimit;
}

/// <summary>Pauses the preview queue when its external executables cannot be started.</summary>
public sealed class FilePreviewInfrastructureException(string message, Exception? innerException = null)
    : IOException(message, innerException);

/// <summary>Identifies an output limit too small for an otherwise decodable image.</summary>
public sealed class FilePreviewBudgetException : Exception
{
    public FilePreviewBudgetException(int requiredBytes = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requiredBytes);
        RequiredBytes = requiredBytes;
    }

    public int RequiredBytes { get; }
}

/// <summary>Stores private derived preview bytes separately from original file objects.</summary>
public interface IFilePreviewStore
{
    long BudgetBytes { get; }
    long UsedBytes { get; }
    long ReservedBytes { get; }
    ValueTask ReserveAsync(Guid operationId, long bytes, CancellationToken cancellationToken = default);
    ValueTask ReleaseReservationAsync(Guid operationId, CancellationToken cancellationToken = default);

    Task<string> StoreAsync(Guid previewId, Guid operationId, Stream content, long expectedLength,
        CancellationToken cancellationToken = default);

    Task<Stream> OpenReadAsync(string storageKey, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(string storageKey, CancellationToken cancellationToken = default);

    /// <summary>Removes unreferenced derivatives and returns referenced keys whose bytes are missing.</summary>
    Task<IReadOnlySet<string>> ReconcileAsync(IReadOnlySet<string> liveStorageKeys,
        CancellationToken cancellationToken = default);
}
