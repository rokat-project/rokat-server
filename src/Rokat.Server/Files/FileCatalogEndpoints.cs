using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Channels;
using Rokat.Server.Security;
using static Rokat.Server.Files.FileEndpointSupport;
using ChannelPermission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Files;

/// <summary>Lists and changes file publications in the shared catalog.</summary>
internal static class FileCatalogEndpoints
{
    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(ProtocolConstants.FileCatalogPath, GetCatalogAsync)
            .AddEndpointFilter<FileApiExceptionFilter>();
        endpoints.MapPost(ProtocolConstants.FileCatalogPath + "/publish", PublishAsync)
            .AddEndpointFilter<FileApiExceptionFilter>();
        endpoints.MapPut(ProtocolConstants.FileCatalogItemPath, UpdateCatalogAsync)
            .AddEndpointFilter<FileApiExceptionFilter>();
        endpoints.MapDelete(ProtocolConstants.FileCatalogItemPath, DeleteCatalogAsync)
            .AddEndpointFilter<FileApiExceptionFilter>();
        endpoints.MapDelete(ProtocolConstants.FileAttachmentDeletePath, DeleteAttachmentAsync)
            .AddEndpointFilter<FileApiExceptionFilter>();
    }

    internal static async Task<IResult> GetCatalogAsync(HttpContext context, RokatDbContext database,
        ChannelAuthorizationService authorization, CancellationToken cancellationToken)
    {
        var userId = TextChannelEndpoints.UserId(context);
        await using var snapshot = await database.BeginReadSnapshotAsync(cancellationToken);
        await authorization.RequireServerAsync(userId, ChannelPermission.UseFileStorage, cancellationToken);
        var folderId = ParseGuid(context.Request.Query["folderId"]);
        var global = bool.TryParse(context.Request.Query["global"], out var all) && all;
        var search = context.Request.Query["search"].FirstOrDefault();
        var sort = context.Request.Query["sort"].FirstOrDefault()?.ToLowerInvariant() ?? "name";
        var limit = int.TryParse(context.Request.Query["limit"], out var requestedLimit)
            ? Math.Clamp(requestedLimit, 1, 200)
            : 50;
        var offset = int.TryParse(context.Request.Query["cursor"], out var requestedOffset)
            ? Math.Max(0, requestedOffset)
            : 0;
        var folders = await database.FileFolders.AsNoTracking().Where(x => x.ParentFolderId == folderId)
            .OrderBy(x => x.NormalizedName).ToListAsync(cancellationToken);
        var catalogFiles = database.CatalogFiles.AsNoTracking().Where(x => global || x.FolderId == folderId);
        if (!string.IsNullOrWhiteSpace(search))
            catalogFiles = database.WhereNameContains(catalogFiles, x => x.DisplayName, search);

        var query = catalogFiles
            .Join(database.FileObjects.AsNoTracking(), x => x.FileId, x => x.FileId, (x, file) => new { x, file })
            .Where(x => x.file.State == FileObjectState.Ready);
        query = sort switch
        {
            "date" or "published" => query.OrderByDescending(x => x.x.PublishedAt)
                .ThenBy(x => x.x.CatalogFileId),
            "size" => query.OrderByDescending(x => x.file.Size).ThenBy(x => x.x.DisplayName)
                .ThenBy(x => x.x.CatalogFileId),
            _ => query.OrderBy(x => x.x.DisplayName).ThenBy(x => x.x.CatalogFileId)
        };
        var files = await query.Skip(offset).Take(limit + 1).ToListAsync(cancellationToken);
        await snapshot.CommitAsync(cancellationToken);
        var hasMore = files.Count > limit;
        if (hasMore) files.RemoveAt(files.Count - 1);
        return Results.Ok(new FileCatalogResponse((FileFolderDto[])[.. folders.Select(ToDto)],
            (CatalogFileDto[])[.. files.Select(x => ToDto(x.x, x.file))], hasMore,
            hasMore ? (offset + files.Count).ToString() : null));
    }

    private static async Task<IResult> PublishAsync(HttpContext context, PublishCatalogFileRequest request,
        FileCatalogService catalog, CancellationToken cancellationToken)
    {
        ApiProblemResults.SetRequestId(context, request.RequestId);
        var result = await catalog.PublishAsync(TextChannelEndpoints.UserId(context), request, cancellationToken);
        return Results.Ok(ToDto(result.Catalog, result.File));
    }

    private static async Task<IResult> DeleteCatalogAsync(HttpContext context, Guid catalogFileId,
        FileCatalogService catalog,
        CancellationToken cancellationToken)
    {
        await catalog.RemoveAsync(TextChannelEndpoints.UserId(context), catalogFileId, cancellationToken);

        return Results.NoContent();
    }

    private static async Task<IResult> UpdateCatalogAsync(HttpContext context, Guid catalogFileId,
        UpdateCatalogFileRequest request,
        FileCatalogService catalog, CancellationToken cancellationToken)
    {
        ApiProblemResults.SetRequestId(context, request.RequestId);
        var result = await catalog.ChangeAsync(TextChannelEndpoints.UserId(context), catalogFileId, request,
            cancellationToken);
        return Results.Ok(ToDto(result.Catalog, result.File));
    }

    private static async Task<IResult> DeleteAttachmentAsync(HttpContext context, Guid attachmentId,
        RokatDbContext database,
        FileCatalogService catalog, ChannelAuthorizationService authorization,
        CancellationToken cancellationToken)
    {
        var fileId =
            await new SqliteMessageAttachmentRemovalStore(database, authorization)
                .RemoveAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context), attachmentId,
                    cancellationToken);
        await catalog.DeleteUnreferencedAsync(fileId, cancellationToken);

        return Results.NoContent();
    }
}
