namespace Rokat.Application.Files;

/// <summary>Records deletion intent before removing bytes and leaves failed physical cleanup retryable.</summary>
public sealed class UnreferencedFileDeletion(
    IUnreferencedFileStore store,
    IFileBlobStore blobs,
    IFilePreviewStore previews)
{
    public async Task<bool> DeleteAsync(Guid fileId, Func<DateTimeOffset> utcNow, CancellationToken ct,
        bool deferOnStorageFailure = false)
    {
        if (await store.BeginDeletionAsync(fileId, utcNow(), ct) is not { } candidate) return false;
        try
        {
            await blobs.DeleteAsync(candidate.StorageKey, ct);
            if (!string.IsNullOrWhiteSpace(candidate.PreviewStorageKey))
                await previews.DeleteAsync(candidate.PreviewStorageKey, ct);
        }
        catch (Exception exception) when (deferOnStorageFailure &&
                                          exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        await store.CompleteDeletionAsync(fileId, utcNow(), ct);
        return true;
    }
}
