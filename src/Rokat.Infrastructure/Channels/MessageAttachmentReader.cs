using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

internal sealed record ResolvedMessageAttachment(Guid FileId, string DisplayName, string ContentType);

/// <summary>Reads ready attachment objects and enforces one publication's size budget after scenario-specific source authorization.</summary>
internal sealed class MessageAttachmentReader(RokatDbContext database)
{
    private readonly AttachmentBudget _budget = new();

    public static void RequireCount(int count)
    {
        try
        {
            AttachmentBudget.RequireCount(count);
        }
        catch (FileRuleException exception)
        {
            throw FileRuleErrors.ToApplicationException(exception);
        }
    }

    public async Task<FileObject> ReadReadyObjectAsync(Guid fileId, string unavailableMessage,
        CancellationToken cancellationToken)
    {
        var file = await database.FileObjects.AsNoTracking()
            .SingleOrDefaultAsync(x => x.FileId == fileId && x.State == FileObjectState.Ready, cancellationToken);
        return IncludeReadyObject(file, unavailableMessage);
    }

    private Task<Dictionary<Guid, FileObject>> ReadReadyObjectsAsync(IReadOnlyCollection<Guid> fileIds,
        CancellationToken cancellationToken)
    {
        return database.FileObjects.AsNoTracking()
            .Where(x => fileIds.Contains(x.FileId) && x.State == FileObjectState.Ready)
            .ToDictionaryAsync(x => x.FileId, cancellationToken);
    }

    public Task<Dictionary<Guid, CatalogFile>> ReadCatalogSourcesAsync(IReadOnlyList<Guid> sourceIds,
        IReadOnlyDictionary<Guid, FileUpload> uploads, CancellationToken cancellationToken)
    {
        var ids = sourceIds.Where(id => !uploads.ContainsKey(id)).ToArray();
        return ids.Length == 0
            ? Task.FromResult(new Dictionary<Guid, CatalogFile>())
            : database.CatalogFiles.AsNoTracking().Where(x => ids.Contains(x.CatalogFileId))
                .ToDictionaryAsync(x => x.CatalogFileId, cancellationToken);
    }

    public Task<Dictionary<Guid, FileUpload>> ReadUploadSourcesAsync(Guid userId, IReadOnlyList<Guid> sourceIds,
        CancellationToken cancellationToken, Guid? messageAttachmentChannelId = null)
    {
        var query = database.FileUploads.AsNoTracking().Where(x => sourceIds.Contains(x.UploadId) &&
            x.UserId == userId && x.State == FileUploadState.Completed && x.FileId != null);
        if (messageAttachmentChannelId is { } id)
            query = query.Where(x => x.ChannelId == id && x.Purpose == FileUploadPurpose.MessageAttachment);
        return query.ToDictionaryAsync(x => x.UploadId, cancellationToken);
    }

    public Task<Dictionary<Guid, FileObject>> ReadReadySourcesAsync(IEnumerable<FileUpload> uploads,
        IEnumerable<CatalogFile> catalogFiles, CancellationToken cancellationToken)
    {
        var ids = uploads.Select(upload => upload.FileId!.Value).Concat(catalogFiles.Select(file => file.FileId))
            .Distinct().ToArray();
        return ids.Length == 0
            ? Task.FromResult(new Dictionary<Guid, FileObject>())
            : ReadReadyObjectsAsync(ids, cancellationToken);
    }

    public ResolvedMessageAttachment IncludeSource(FileUpload? upload, CatalogFile? catalog,
        IReadOnlyDictionary<Guid, FileObject> readyFiles, string unavailableMessage)
    {
        if (upload is not null)
        {
            var id = upload.FileId!.Value;
            IncludeReadyObject(readyFiles.GetValueOrDefault(id), unavailableMessage);
            return new ResolvedMessageAttachment(id, upload.OriginalFileName, upload.ContentType);
        }

        if (catalog is null) throw new TextChannelException("FileSourceUnavailable", unavailableMessage);
        IncludeReadyObject(readyFiles.GetValueOrDefault(catalog.FileId), unavailableMessage);
        return new ResolvedMessageAttachment(catalog.FileId, catalog.DisplayName, "application/octet-stream");
    }

    private FileObject IncludeReadyObject(FileObject? file, string unavailableMessage)
    {
        if (file is null)
            throw new TextChannelException("FileSourceUnavailable", unavailableMessage);
        try
        {
            _budget.Include(file.Size);
        }
        catch (FileRuleException exception)
        {
            throw FileRuleErrors.ToApplicationException(exception);
        }

        return file;
    }
}
