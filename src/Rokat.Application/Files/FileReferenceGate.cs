using Rokat.Application.Concurrency;

namespace Rokat.Application.Files;

/// <summary>Serializes short file-reference transitions independently of database writers and physical cleanup.</summary>
public static class FileReferenceGate
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly KeyedOperationGate<Guid> Uploads = new();

    internal static bool IsPreparing(Guid uploadId) => Uploads.IsInUse(uploadId);

    /// <summary>Serializes preparation of one upload without holding the process-wide reference gate.</summary>
    public static ValueTask<IDisposable> EnterUploadAsync(Guid uploadId,
        CancellationToken cancellationToken = default)
    {
        return Uploads.EnterAsync(uploadId, cancellationToken);
    }

    /// <summary>Acquires an idle upload for background recovery without delaying other cleanup.</summary>
    public static bool TryEnterUpload(Guid uploadId, out IDisposable? lease) => Uploads.TryEnter(uploadId, out lease);

    public static ValueTask<IDisposable> EnterAsync(CancellationToken cancellationToken = default)
    {
        return SemaphoreLease.EnterAsync(Gate, cancellationToken);
    }
}
