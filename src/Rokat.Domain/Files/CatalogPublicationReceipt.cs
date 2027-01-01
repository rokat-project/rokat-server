namespace Rokat.Domain.Files;

/// <summary>Retains the original publication command after its mutable catalog entry is renamed, moved or removed.</summary>
public sealed class CatalogPublicationReceipt
{
    private CatalogPublicationReceipt()
    {
    }

    public CatalogPublicationReceipt(Guid requestId, Guid uploadId, Guid fileId, Guid userId, Guid? folderId,
        string displayName, DateTimeOffset at)
    {
        if (requestId == Guid.Empty || uploadId == Guid.Empty || fileId == Guid.Empty || userId == Guid.Empty)
            throw new ArgumentException("Publication command and source identities are required.");
        var name = FileDisplayName.Normalize(displayName);
        RequestId = requestId;
        UploadId = uploadId;
        FileId = fileId;
        PublishedByUserId = userId;
        FolderId = folderId;
        DisplayName = name;
        PublishedAt = at.ToUniversalTime();
    }

    public Guid RequestId { get; private set; }
    public Guid UploadId { get; private set; }
    public Guid FileId { get; private set; }
    public Guid PublishedByUserId { get; private set; }
    public Guid? FolderId { get; private set; }
    public string DisplayName { get; private set; } = string.Empty;
    public DateTimeOffset PublishedAt { get; private set; }

    public void RequireSameRequest(Guid uploadId, Guid userId, Guid? folderId, string displayName)
    {
        if (UploadId != uploadId || PublishedByUserId != userId || FolderId != folderId ||
            DisplayName != FileDisplayName.Normalize(displayName))
            throw new FileRuleException(FileRuleFailure.Conflict,
                "The publication request identity was reused for another operation.");
    }
}
