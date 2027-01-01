using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Channels;
using static Rokat.Server.Files.FileEndpointSupport;
using ChannelPermission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Files;

/// <summary>Authorizes file downloads and previews against the current catalog or message reference.</summary>
internal static class FileDownloadEndpoints
{
    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(ProtocolConstants.FileCatalogItemPath + "/download", DownloadCatalogAsync)
            .AddEndpointFilter<FileApiExceptionFilter>();
        endpoints.MapGet(ProtocolConstants.FileCatalogPreviewPath, PreviewCatalogAsync)
            .AddEndpointFilter<FileApiExceptionFilter>();
        endpoints.MapGet(ProtocolConstants.FileAttachmentDownloadPath, DownloadAttachmentAsync)
            .AddEndpointFilter<FileApiExceptionFilter>();
        endpoints.MapGet(ProtocolConstants.FileAttachmentPreviewPath, PreviewAttachmentAsync)
            .AddEndpointFilter<FileApiExceptionFilter>();
        endpoints.MapGet(ProtocolConstants.FileCatalogContentPath, ContentCatalogAsync)
            .AddEndpointFilter<FileApiExceptionFilter>();
        endpoints.MapGet(ProtocolConstants.FileAttachmentContentPath, ContentAttachmentAsync)
            .AddEndpointFilter<FileApiExceptionFilter>();
    }

    private static async Task<IResult> DownloadCatalogAsync(HttpContext context, Guid catalogFileId,
        RokatDbContext database,
        IFileBlobStore blobs, ChannelAuthorizationService authorization, CancellationToken cancellationToken)
    {
        var (publication, file) = await ReadCatalogAsync(context, catalogFileId, database, authorization,
            cancellationToken);
        return await DownloadOriginalAsync(context, file, blobs, "application/octet-stream", publication.DisplayName,
            cancellationToken);
    }

    private static async Task<IResult> PreviewCatalogAsync(HttpContext context, Guid catalogFileId,
        RokatDbContext database,
        IFilePreviewStore previews, IFileBlobStore blobs, ChannelAuthorizationService authorization,
        CancellationToken cancellationToken)
    {
        var (_, file) = await ReadCatalogAsync(context, catalogFileId, database, authorization,
            cancellationToken);
        return await DisplayAsync(context, file, blobs, previews, cancellationToken);
    }

    private static async Task<IResult> DownloadAttachmentAsync(HttpContext context, Guid attachmentId,
        RokatDbContext database,
        IFileBlobStore blobs, ChannelAuthorizationService authorization, CancellationToken cancellationToken)
    {
        var (attachment, file) = await ReadAttachmentAsync(context, attachmentId, database, authorization,
            cancellationToken);
        return await DownloadOriginalAsync(context, file, blobs, attachment.ContentType, attachment.DisplayName,
            cancellationToken);
    }

    private static async Task<IResult> DownloadOriginalAsync(HttpContext context, FileObject file, IFileBlobStore blobs,
        string contentType, string displayName, CancellationToken cancellationToken)
    {
        var stream = await blobs.OpenReadAsync(file.StorageKey, cancellationToken);
        return Results.Stream(stream, contentType, SafeName(displayName),
            entityTag: ImageEntityTag(context, $"original|{file.FileId:D}|{file.Sha256}"),
            enableRangeProcessing: true);
    }

    private static async Task<IResult> PreviewAttachmentAsync(HttpContext context, Guid attachmentId,
        RokatDbContext database,
        IFilePreviewStore previews, IFileBlobStore blobs, ChannelAuthorizationService authorization,
        CancellationToken cancellationToken)
    {
        var (_, file) = await ReadAttachmentAsync(context, attachmentId, database, authorization,
            cancellationToken);
        return await DisplayAsync(context, file, blobs, previews, cancellationToken);
    }

    private static async Task<IResult> DisplayAsync(HttpContext context, FileObject file, IFileBlobStore blobs,
        IFilePreviewStore previews, CancellationToken cancellationToken)
    {
        if (file.IsPreviewPending(GeneratedFilePreview.Version))
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.RetryAfter = "1";
            return Results.StatusCode(StatusCodes.Status202Accepted);
        }

        if (file.PreviewState != FilePreviewState.Ready ||
            (!file.PreviewUsesOriginal && string.IsNullOrWhiteSpace(file.PreviewStorageKey)))
            throw FileError(ApiErrorCodes.FileNotFound, "A display asset is not available.");
        var stream = file.PreviewUsesOriginal
            ? await blobs.OpenReadAsync(file.StorageKey, cancellationToken)
            : await previews.OpenReadAsync(file.PreviewStorageKey!, cancellationToken);
        return Results.Stream(stream, file.PreviewContentType, entityTag: ImageEntityTag(context,
                $"display|{file.FileId:D}|{file.PreviewVersion}|{file.PreviewStorageKey ?? file.Sha256}"),
            enableRangeProcessing: false);
    }

    private static async Task<IResult> ContentCatalogAsync(HttpContext context, Guid catalogFileId,
        RokatDbContext database,
        IFileBlobStore blobs, IFileContentReader reader, ChannelAuthorizationService authorization,
        CancellationToken cancellationToken)
    {
        var (publication, file) = await ReadCatalogAsync(context, catalogFileId, database, authorization,
            cancellationToken);
        return ContentResult(context, publication.DisplayName, file.StorageKey, blobs, reader);
    }

    private static async Task<IResult> ContentAttachmentAsync(HttpContext context, Guid attachmentId,
        RokatDbContext database,
        IFileBlobStore blobs, IFileContentReader reader, ChannelAuthorizationService authorization,
        CancellationToken cancellationToken)
    {
        var (attachment, file) = await ReadAttachmentAsync(context, attachmentId, database, authorization,
            cancellationToken);
        return ContentResult(context, attachment.DisplayName, file.StorageKey, blobs, reader);
    }

    private static async Task<(CatalogFile Publication, FileObject File)> ReadCatalogAsync(HttpContext context,
        Guid catalogFileId, RokatDbContext database, ChannelAuthorizationService authorization,
        CancellationToken cancellationToken)
    {
        await authorization.RequireServerAsync(TextChannelEndpoints.UserId(context),
            ChannelPermission.UseFileStorage, cancellationToken);
        var item = await database.CatalogFiles.AsNoTracking()
                       .Join(database.FileObjects.AsNoTracking(), publication => publication.FileId,
                           file => file.FileId,
                           (publication, file) => new { Publication = publication, File = file })
                       .SingleOrDefaultAsync(item => item.Publication.CatalogFileId == catalogFileId &&
                                                     item.File.State == FileObjectState.Ready, cancellationToken)
                   ?? throw FileError(ApiErrorCodes.FileNotFound, "The catalog publication was not found.");
        return (item.Publication, item.File);
    }

    private static async Task<(MessageAttachment Attachment, FileObject File)> ReadAttachmentAsync(HttpContext context,
        Guid attachmentId, RokatDbContext database, ChannelAuthorizationService authorization,
        CancellationToken cancellationToken)
    {
        var item = await database.MessageAttachments.AsNoTracking()
                       .Join(database.Messages.AsNoTracking(), attachment => attachment.MessageId,
                           message => message.Id,
                           (attachment, message) => new { Attachment = attachment, Message = message })
                       .Join(database.FileObjects.AsNoTracking(), item => item.Attachment.FileId, file => file.FileId,
                           (item, file) => new { item.Attachment, item.Message, File = file })
                       .Where(item => item.Attachment.AttachmentId == attachmentId && !item.Message.IsDeleted &&
                                      item.File.State == FileObjectState.Ready)
                       .Select(item => new { item.Attachment, item.Message.ChannelId, item.File })
                       .SingleOrDefaultAsync(cancellationToken)
                   ?? throw FileError(ApiErrorCodes.FileNotFound, "The attachment was not found.");
        await authorization.RequireAsync(TextChannelEndpoints.UserId(context), item.ChannelId,
            ChannelPermission.ViewChannel, cancellationToken);
        return (item.Attachment, item.File);
    }

    private static IResult ContentResult(HttpContext context, string name, string storageKey, IFileBlobStore blobs,
        IFileContentReader reader)
    {
        if (!FileContentKinds.HasContent(name))
            throw FileError(ApiErrorCodes.FileNotFound, "A text preview is not available.");
        int? lines = null;
        if (context.Request.Query.TryGetValue("lines", out var value))
        {
            if (!int.TryParse(value, out var count) ||
                count is not FileContentKinds.CollapsedLines and not FileContentKinds.ExpandedLines)
                throw FileError(ApiErrorCodes.InvalidRequest, "The excerpt size is invalid.");
            lines = count;
        }

        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers.Vary = "Authorization";
        return Results.Stream(async destination =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            await reader.WriteAsync(token => blobs.OpenReadAsync(storageKey, token), name, destination, lines,
                deadline.Token);
        }, "text/plain; charset=utf-8");
    }
}
