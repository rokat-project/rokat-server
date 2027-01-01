using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Channels;
using static Rokat.Server.Files.FileEndpointSupport;
using ChannelPermission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Files;

/// <summary>Creates, moves, renames and removes catalog folders while enforcing ownership and hierarchy limits.</summary>
internal static class FileFolderEndpoints
{
    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(ProtocolConstants.FileFoldersPath, GetFoldersAsync)
            .AddEndpointFilter<FileApiExceptionFilter>();
        endpoints.MapPost(ProtocolConstants.FileFoldersPath, CreateFolderAsync)
            .AddEndpointFilter<FileApiExceptionFilter>();
        endpoints.MapPut(ProtocolConstants.FileFolderPath, UpdateFolderAsync)
            .AddEndpointFilter<FileApiExceptionFilter>();
        endpoints.MapDelete(ProtocolConstants.FileFolderPath, DeleteFolderAsync)
            .AddEndpointFilter<FileApiExceptionFilter>();
    }

    private static async Task<IResult> GetFoldersAsync(HttpContext context, RokatDbContext database,
        ChannelAuthorizationService authorization, CancellationToken cancellationToken)
    {
        await authorization.RequireServerAsync(TextChannelEndpoints.UserId(context),
            ChannelPermission.UseFileStorage, cancellationToken);
        return Results.Ok((await database.FileFolders.AsNoTracking().OrderBy(x => x.NormalizedName)
            .ToListAsync(cancellationToken)).Select(ToDto).ToArray());
    }

    private static async Task<IResult> CreateFolderAsync(HttpContext context, CreateFileFolderRequest request,
        FileFolderService folders, CancellationToken cancellationToken)
    {
        var folder = await folders.CreateAsync(TextChannelEndpoints.UserId(context), request.Name,
            request.ParentFolderId, cancellationToken);
        return Results.Ok(ToDto(folder));
    }

    private static async Task<IResult> UpdateFolderAsync(HttpContext context, Guid folderId,
        UpdateFileFolderRequest request,
        FileFolderService folders, CancellationToken cancellationToken)
    {
        var folder = await folders.ChangeAsync(TextChannelEndpoints.UserId(context), folderId, request.Name,
            request.ParentFolderId, request.ExpectedVersion, cancellationToken);
        return Results.Ok(ToDto(folder));
    }

    private static async Task<IResult> DeleteFolderAsync(HttpContext context, Guid folderId, FileFolderService folders,
        CancellationToken cancellationToken)
    {
        var expectedVersion = long.TryParse(context.Request.Query["expectedVersion"], out var parsedVersion)
            ? parsedVersion
            : 0;
        await folders.RemoveAsync(TextChannelEndpoints.UserId(context), folderId, expectedVersion,
            cancellationToken);
        return Results.NoContent();
    }
}
