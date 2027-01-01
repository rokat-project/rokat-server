namespace Rokat.Infrastructure.Files;

public sealed record OwnedFileObject(string StorageKey, long Size, DateTimeOffset LastWriteAt);

public sealed record OwnedObjectScan(IReadOnlyList<OwnedFileObject> Objects, bool Completed);

public enum OrphanObjectDeletion
{
    Deleted,
    Missing,
    Changed,
    Busy
}
