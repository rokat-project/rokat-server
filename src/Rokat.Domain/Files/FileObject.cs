namespace Rokat.Domain.Files;

/// <summary>Tracks one immutable physical file object and its reconciliation state.</summary>
public sealed class FileObject
{
    private FileObject()
    {
    }

    public FileObject(Guid fileId, string storageKey, long size, string sha256, Guid uploadedByUserId,
        DateTimeOffset createdAt)
    {
        if (fileId == Guid.Empty) throw new ArgumentException("A file identity is required.", nameof(fileId));
        if (uploadedByUserId == Guid.Empty)
            throw new ArgumentException("A file owner is required.", nameof(uploadedByUserId));
        ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);
        if (storageKey.Length > 128) throw new ArgumentOutOfRangeException(nameof(storageKey));
        if (sha256.Length > 128) throw new ArgumentOutOfRangeException(nameof(sha256));
        ArgumentOutOfRangeException.ThrowIfNegative(size);

        FileId = fileId;
        StorageKey = storageKey;
        Size = size;
        Sha256 = sha256;
        UploadedByUserId = uploadedByUserId;
        CreatedAt = createdAt.ToUniversalTime();
        State = FileObjectState.Uploading;
        PreviewState = FilePreviewState.Pending;
    }

    public Guid FileId { get; private set; }
    public string StorageKey { get; private set; } = string.Empty;
    public long Size { get; private set; }
    public string Sha256 { get; private set; } = string.Empty;
    public Guid UploadedByUserId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? DeletedAt { get; private set; }
    public FileObjectState State { get; private set; }
    public FilePreviewState PreviewState { get; private set; }
    public int PreviewVersion { get; private set; }
    public string? PreviewStorageKey { get; private set; }
    public long? PreviewSize { get; private set; }
    public int? PreviewWidth { get; private set; }
    public int? PreviewHeight { get; private set; }
    public bool IsAnimated { get; private set; }
    public bool PreviewUsesOriginal { get; private set; }
    public string PreviewContentType { get; private set; } = "image/png";
    public int PreviewAttempts { get; private set; }
    public DateTimeOffset? PreviewNextAttemptAt { get; private set; }
    public int PreviewRequiredBudgetBytes { get; private set; }

    public void RequireReady()
    {
        if (State != FileObjectState.Ready)
            throw new FileRuleException(FileRuleFailure.SourceUnavailable, "The file is no longer ready.");
    }

    /// <summary>Identifies previews that still need generation for the current format version.</summary>
    public bool IsPreviewPending(int currentVersion)
    {
        return PreviewVersion != currentVersion ||
               PreviewState is FilePreviewState.Pending or FilePreviewState.RetryScheduled
                   or FilePreviewState.WaitingForBudget;
    }

    /// <summary>Counts work admitted by the preview budget, including temporary source failures.</summary>
    public void BeginPreviewAttempt()
    {
        if (State != FileObjectState.Ready)
            throw new InvalidOperationException("Only ready files can have previews generated.");
        PreviewAttempts = Math.Min(int.MaxValue - 1, PreviewAttempts) + 1;
    }

    /// <summary>Defers recoverable work without making immutable decode errors eligible again.</summary>
    public void DeferPreview(FilePreviewState state, DateTimeOffset nextAttemptAt, int version,
        int? requiredBudgetBytes = null)
    {
        if (state is not (FilePreviewState.RetryScheduled or FilePreviewState.WaitingForBudget))
            throw new ArgumentOutOfRangeException(nameof(state));
        if (requiredBudgetBytes < 0) throw new ArgumentOutOfRangeException(nameof(requiredBudgetBytes));
        SetPreview(state, version);
        PreviewNextAttemptAt = nextAttemptAt.ToUniversalTime();
        if (requiredBudgetBytes.HasValue) PreviewRequiredBudgetBytes = requiredBudgetBytes.Value;
    }

    /// <summary>Replaces pending metadata only after the complete immutable bytes have been verified.</summary>
    public void RecordStored(string storageKey, long size, string sha256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);
        if (sha256.Length > 128) throw new ArgumentOutOfRangeException(nameof(sha256));
        if (size != Size || storageKey != StorageKey ||
            State is not (FileObjectState.Uploading or FileObjectState.Completing))
            throw new InvalidOperationException("The stored bytes do not match the pending file object.");
        Sha256 = sha256;
        MarkReady();
    }

    /// <summary>Marks the object while its staged bytes are being verified and promoted.</summary>
    public void MarkCompleting()
    {
        if (State != FileObjectState.Uploading)
            throw new InvalidOperationException("Only an uploading object can be completed.");
        State = FileObjectState.Completing;
    }

    /// <summary>Moves a physically completed object into the ready state.</summary>
    public void MarkReady()
    {
        switch (State)
        {
            case FileObjectState.Deleting or FileObjectState.Deleted:
                throw new InvalidOperationException("A deleted file cannot become ready.");
            case FileObjectState.Ready:
                return;
            case FileObjectState.Uploading or FileObjectState.Completing:
                break;
        }
        State = FileObjectState.Ready;
    }

    /// <summary>Marks an object for durable physical cleanup after its last reference disappears.</summary>
    public void MarkDeleting(DateTimeOffset at)
    {
        if (State is FileObjectState.Deleting or FileObjectState.Deleted) return;
        State = FileObjectState.Deleting;
        DeletedAt = at.ToUniversalTime();
    }

    /// <summary>Records source removal. Reconciliation can reclaim a busy preview later.</summary>
    public void MarkDeleted(DateTimeOffset at)
    {
        if (State == FileObjectState.Deleted) return;
        State = FileObjectState.Deleted;
        DeletedAt = at.ToUniversalTime();
    }

    /// <summary>Discards a missing or obsolete derivative and makes the source eligible for regeneration.</summary>
    public void InvalidatePreview(int version)
    {
        var resetAttempts = version != PreviewVersion;
        SetPreview(FilePreviewState.Pending, version);
        if (resetAttempts) PreviewAttempts = 0;
    }

    public void MarkPreviewUnavailable(int version)
    {
        SetPreview(FilePreviewState.Unavailable, version);
    }

    public void MarkPreviewFailed(int version)
    {
        SetPreview(FilePreviewState.Failed, version);
    }

    /// <summary>Records a verified derivative or direct animation without exposing arbitrary state changes.</summary>
    public void RecordPreview(int version, string? storageKey, long size,
        int width, int height, string contentType = "image/png", bool isAnimated = false,
        bool usesOriginal = false)
    {
        SetPreview(FilePreviewState.Ready, version, storageKey, size, width, height, contentType, isAnimated,
            usesOriginal);
    }

    private void SetPreview(FilePreviewState state, int version, string? storageKey = null, long? size = null,
        int? width = null, int? height = null, string contentType = "image/png", bool isAnimated = false,
        bool usesOriginal = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(version);
        if (state == FilePreviewState.Ready)
        {
            if (width is not > 0 || height is not > 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (!usesOriginal) ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);
            if (size is not > 0) throw new ArgumentOutOfRangeException(nameof(size));
            if (usesOriginal)
            {
                if (!isAnimated || storageKey is not null)
                    throw new ArgumentException("Only a direct animation can use original display bytes.");
                if (size != Size)
                    throw new ArgumentException("A direct animation must describe the immutable original bytes.",
                        nameof(size));
            }
            if (contentType is not ("image/png" or "image/gif" or "image/webp"))
                throw new ArgumentOutOfRangeException(nameof(contentType));
        }

        if (version != PreviewVersion ||
            state is FilePreviewState.Ready or FilePreviewState.Unavailable or FilePreviewState.Failed)
            PreviewRequiredBudgetBytes = 0;
        PreviewState = state;
        PreviewVersion = version;
        PreviewStorageKey = storageKey;
        PreviewSize = size;
        IsAnimated = state == FilePreviewState.Ready && isAnimated;
        PreviewUsesOriginal = state == FilePreviewState.Ready && usesOriginal;
        PreviewContentType = contentType;
        PreviewWidth = width;
        PreviewHeight = height;
        PreviewNextAttemptAt = null;
    }
}

public enum FileObjectState
{
    Uploading,
    Completing,
    Ready,
    Deleting,
    Deleted
}

public enum FilePreviewState
{
    Pending,
    Ready,
    Unavailable,
    Failed,
    RetryScheduled,
    WaitingForBudget
}
