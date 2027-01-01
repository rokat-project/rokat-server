using Microsoft.AspNetCore.SignalR;
using Rokat.Application.Media;
using Rokat.Application.Operations;
using Rokat.Infrastructure.Operations;
using Rokat.Server.Realtime;

namespace Rokat.Server.Security;

/// <summary>Maps authenticated creator-only endpoints for the initial server setup workflow.</summary>
public static class ServerSetupEndpoints
{
    private const int MaximumImageBytes = 8 * 1024 * 1024;

    public static void MapServerSetupEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(ProtocolConstants.ServerSetupPath, ReadDraftAsync);
        endpoints.MapPut(ProtocolConstants.ServerSetupPath, SaveDraftAsync);
        endpoints.MapPost(ProtocolConstants.ServerSetupCompletePath, CompleteAsync);
        endpoints.MapGet(ProtocolConstants.ServerSetupImagesPath, ReadImageAsync);
        endpoints.MapPut(ProtocolConstants.ServerSetupImagesPath, SetImageAsync);
        endpoints.MapDelete(ProtocolConstants.ServerSetupImagesPath, DeleteImageAsync);
        endpoints.MapGet(ProtocolConstants.ServerSetupImagesPath + "/crop", ReadCropAsync);
        endpoints.MapPut(ProtocolConstants.ServerSetupImagesPath + "/crop", SaveCropAsync);
    }

    private static async Task<IResult> ReadDraftAsync(HttpContext context, SqliteServerSetupStore store,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var principal = Principal(context);
        return Results.Ok(await store.ReadDraftAsync(principal.UserId, cancellationToken, principal));
    }

    private static async Task<IResult> SaveDraftAsync(HttpContext context, SqliteServerSetupStore store,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var request = await context.Request.ReadFromJsonAsync<SaveServerSetupDraftRequest>(cancellationToken)
                      ?? throw new ArgumentException("A setup draft is required.");
        var principal = Principal(context);
        return Results.Ok(
            await store.SaveDraftAsync(principal.UserId, request, cancellationToken, principal));
    }

    private static async Task<IResult> ReadImageAsync(HttpContext context, SqliteServerSetupStore store,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        var principal = Principal(context);
        var media = await store.ReadImageAsync(principal.UserId, ImageKind(context), cancellationToken, principal);
        return media is null ? Results.NotFound() : Results.Bytes(media.Content, media.ContentType);
    }

    private static async Task<IResult> SetImageAsync(HttpContext context, SqliteServerSetupStore store,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var revision = ParseRevision(context);
        var form = await context.Request.ReadFormAsync(cancellationToken);
        if (form.Files.Count != 1 || form.Files[0].Name != "file" ||
            form.Files[0].Length is <= 0 or > MaximumImageBytes)
            throw new ServerSetupException("InvalidRequest");
        await using var stream = form.Files[0].OpenReadStream();
        using var buffer = new MemoryStream((int)form.Files[0].Length);
        await stream.CopyToAsync(buffer, cancellationToken);
        if (buffer.Length > MaximumImageBytes) throw new ServerSetupException("InvalidRequest");
        var principal = Principal(context);
        return Results.Ok(await store.SetImageAsync(principal.UserId, ImageKind(context), revision,
            buffer.ToArray(), cancellationToken, principal));
    }

    private static async Task<IResult> DeleteImageAsync(HttpContext context, SqliteServerSetupStore store,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var principal = Principal(context);
        return Results.Ok(await store.SetImageAsync(principal.UserId, ImageKind(context), ParseRevision(context),
            null, cancellationToken, principal));
    }

    private static async Task<IResult> ReadCropAsync(HttpContext context, SqliteServerSetupStore store,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var principal = Principal(context);
        var crop = await store.ReadCropAsync(principal.UserId, ImageKind(context), cancellationToken, principal);
        return crop is null ? Results.NotFound() : Results.Ok(crop);
    }

    private static async Task<IResult> SaveCropAsync(HttpContext context, SqliteServerSetupStore store,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var crop = await context.Request.ReadFromJsonAsync<ProfileCropDto>(cancellationToken)
                   ?? throw new ServerSetupException("InvalidRequest");
        var principal = Principal(context);
        return Results.Ok(await store.SaveCropAsync(principal.UserId, ImageKind(context), ParseRevision(context),
            crop, cancellationToken, principal));
    }

    private static async Task<IResult> CompleteAsync(HttpContext context, SqliteServerSetupStore store,
        ServerInfoService serverInfo, MediaOptions media, IHubContext<AppHub, IAppClient> hub,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var request = await context.Request.ReadFromJsonAsync<CompleteServerSetupRequest>(cancellationToken)
                      ?? throw new ArgumentException("A setup revision is required.");
        var principal = Principal(context);
        var firstTextChannelId = await store.CompleteAsync(principal.UserId, request, cancellationToken, principal);
        var info = PublicServerInfo.Create(await serverInfo.GetAsync(cancellationToken), media.Enabled);
        await hub.Clients.All.ServerInfoChanged(info);
        return Results.Ok(new CompleteServerSetupResponse(info, firstTextChannelId));
    }

    private static Application.Security.SessionPrincipal Principal(HttpContext context)
    {
        var principal = RokatAccessAuthenticationHandler.RequirePrincipal(context);
        return principal.IsBot ? throw new ServerSetupException("ServerSetupForbidden") : principal;
    }

    private static string ImageKind(HttpContext context)
    {
        return context.Request.RouteValues["kind"]?.ToString() ?? string.Empty;
    }

    private static long ParseRevision(HttpContext context)
    {
        return long.TryParse(context.Request.Query["revision"], out var revision) && revision >= 0
            ? revision
            : throw new ServerSetupException("InvalidRequest");
    }
}
