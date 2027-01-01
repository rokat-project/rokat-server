namespace Rokat.Domain.Files;

/// <summary>Represents a shared catalog folder; it is a database record rather than a disk directory.</summary>
public sealed class FileFolder
{
    private FileFolder()
    {
    }

    public FileFolder(Guid folderId, Guid ownerUserId, string name, Guid? parentFolderId, DateTimeOffset createdAt)
    {
        if (folderId == Guid.Empty) throw new ArgumentException("A folder identity is required.", nameof(folderId));
        if (ownerUserId == Guid.Empty) throw new ArgumentException("A folder owner is required.", nameof(ownerUserId));
        if (parentFolderId == folderId)
            throw new ArgumentException("A folder cannot contain itself.", nameof(parentFolderId));
        SetName(name);
        FolderId = folderId;
        OwnerUserId = ownerUserId;
        ParentFolderId = parentFolderId;
        ParentScopeId = parentFolderId ?? Guid.Empty;
        CreatedAt = createdAt.ToUniversalTime();
        UpdatedAt = CreatedAt;
    }

    public Guid FolderId { get; private set; }
    public Guid? ParentFolderId { get; private set; }

    /// <summary>Non-null sentinel used to make root sibling uniqueness portable across database providers.</summary>
    public Guid ParentScopeId { get; private set; }

    public string Name { get; private set; } = string.Empty;
    public string NormalizedName { get; private set; } = string.Empty;
    public Guid OwnerUserId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public long Version { get; private set; } = 1;

    /// <summary>Changes the folder name and parent as one optimistic mutation.</summary>
    public void Change(string name, Guid? parentFolderId, DateTimeOffset at)
    {
        if (parentFolderId == FolderId)
            throw new ArgumentException("A folder cannot contain itself.", nameof(parentFolderId));
        var version = checked(Version + 1);
        SetName(name);
        ParentFolderId = parentFolderId;
        ParentScopeId = parentFolderId ?? Guid.Empty;
        UpdatedAt = at.ToUniversalTime();
        Version = version;
    }

    /// <summary>Validates and normalizes a folder name for sibling uniqueness checks.</summary>
    public static (string Name, string NormalizedName) NormalizeName(string name)
    {
        var normalized = FileDisplayName.Normalize(name, 128);
        return (normalized, normalized.ToUpperInvariant());
    }

    public void RequireVersion(long expectedVersion)
    {
        if (expectedVersion < 1 || Version != expectedVersion)
            throw new FileRuleException(FileRuleFailure.Conflict, "The folder changed concurrently.");
    }

    public static void RequireEmpty(bool hasFolders, bool hasFiles)
    {
        if (hasFolders || hasFiles)
            throw new FileRuleException(FileRuleFailure.FolderNotEmpty, "Only empty folders can be removed.");
    }

    private void SetName(string name)
    {
        var normalized = NormalizeName(name);
        Name = normalized.Name;
        NormalizedName = normalized.NormalizedName;
    }
}
