namespace Rokat.Domain.Files;

/// <summary>Publishes a physical file into the shared catalog with its own access identity.</summary>
public sealed class CatalogFile
{
    private CatalogFile()
    {
    }

    public CatalogFile(Guid catalogFileId, Guid fileId, Guid publishedByUserId, Guid? folderId, string displayName,
        DateTimeOffset publishedAt)
    {
        if (catalogFileId == Guid.Empty || fileId == Guid.Empty || publishedByUserId == Guid.Empty)
            throw new ArgumentException("Catalog and owner identities are required.");
        var name = FileDisplayName.Normalize(displayName);
        CatalogFileId = catalogFileId;
        FileId = fileId;
        PublishedByUserId = publishedByUserId;
        FolderId = folderId;
        DisplayName = name;
        PublishedAt = publishedAt.ToUniversalTime();
    }

    public Guid CatalogFileId { get; private set; }
    public Guid FileId { get; private set; }
    public Guid? FolderId { get; private set; }
    public Guid PublishedByUserId { get; private set; }
    public string DisplayName { get; private set; } = string.Empty;
    public DateTimeOffset PublishedAt { get; private set; }
    public long Version { get; private set; } = 1;

    /// <summary>Changes name and destination as one optimistic mutation without leaving partial state.</summary>
    public void Change(string displayName, Guid? folderId)
    {
        var name = FileDisplayName.Normalize(displayName);
        var version = checked(Version + 1);
        DisplayName = name;
        FolderId = folderId;
        Version = version;
    }

    public void RequireVersion(long expectedVersion)
    {
        if (expectedVersion < 1 || Version != expectedVersion)
            throw new FileRuleException(FileRuleFailure.Conflict, "The catalog publication changed concurrently.");
    }
}
