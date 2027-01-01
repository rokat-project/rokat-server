using Microsoft.AspNetCore.SignalR;
using Rokat.Application.Media;
using Rokat.Application.Operations;
using Rokat.Application.Security;
using Rokat.Server.Realtime;

namespace Rokat.Server.Security;

/// <summary>Maps separately authenticated administrator reads and explicit, complete server appearance publication.</summary>
public static class ServerAppearanceEndpoints
{
    public static void MapServerAppearanceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(ProtocolConstants.AdminAppearancePath, ReadAsync)
            .WithMetadata(new AdministrationEndpointAccess("appearance"));
        endpoints.MapPut(ProtocolConstants.AdminAppearancePath, PublishAsync)
            .WithMetadata(new AdministrationEndpointAccess("appearance"));
        endpoints.MapGet(ProtocolConstants.AdminBannerSourcePath,
            async (HttpContext context, ServerAppearanceService service, CancellationToken ct) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                var source = await service.ReadBannerSourceAsync(Token(context), ct);
                return source is null ? Results.NotFound() : Results.Ok(source);
            }).WithMetadata(new AdministrationEndpointAccess("appearance"));
        endpoints.MapGet(ProtocolConstants.AdminCoverSourcePath,
            async (HttpContext context, ServerAppearanceService service, CancellationToken ct) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                var source = await service.ReadCoverSourceAsync(Token(context), ct);
                return source is null ? Results.NotFound() : Results.Ok(source);
            }).WithMetadata(new AdministrationEndpointAccess("appearance"));
        endpoints.MapGet(ProtocolConstants.ServerBannerPath,
            async (HttpContext context, IServerAppearanceStore store, ServerInfoService info,
                CancellationToken ct) =>
            {
                context.Response.Headers.CacheControl = "no-cache";
                if ((await info.GetAsync(ct)).SetupRequired) return Results.NotFound();
                return Artwork(await store.ReadBannerAsync(ct));
            }).AllowAnonymous();
        endpoints.MapGet(ProtocolConstants.ServerIconPath,
            async (HttpContext context, IServerAppearanceStore store, ServerInfoService info,
                CancellationToken ct) =>
            {
                context.Response.Headers.CacheControl = "no-cache";
                context.Response.Headers.XContentTypeOptions = "nosniff";
                if ((await info.GetAsync(ct)).SetupRequired) return Results.NotFound();
                return Artwork(await store.ReadBannerAsync(ct));
            }).AllowAnonymous();
        endpoints.MapGet(ProtocolConstants.ServerCoverPath,
            async (HttpContext context, IServerAppearanceStore store, ServerInfoService info,
                CancellationToken ct) =>
            {
                context.Response.Headers.CacheControl = "no-cache";
                context.Response.Headers.XContentTypeOptions = "nosniff";
                if ((await info.GetAsync(ct)).SetupRequired) return Results.NotFound();
                return Artwork(await store.ReadCoverAsync(ct));
            }).AllowAnonymous();
    }

    private static IResult Artwork(ServerCoverMedia? published) =>
        published is null ? Results.NotFound() : Results.Bytes(published.Content, published.ContentType);

    private static async Task<IResult> ReadAsync(HttpContext context, ServerAppearanceService service,
        CancellationToken cancellationToken)
    {
        return Results.Ok(ToContract(await service.ReadForAdministratorAsync(Token(context), cancellationToken)));
    }

    private static async Task<IResult> PublishAsync(HttpContext context, ServerAppearanceService service,
        ServerInfoService serverInfo, MediaOptions media, IHubContext<AppHub, IAppClient> hub,
        CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<ServerAppearancePublishRequest>(cancellationToken);
        if (request is null) throw new ArgumentException("RequestId is required.");
        ApiRequestReader.RequireRequestId(context, request.RequestId);
        var result = await service.PublishAsync(Token(context),
            new PublishServerAppearanceCommand(request.RequestId, request.ExpectedVersion,
                request.LightAccentColor, request.DarkAccentColor, request.Description,
                request.Rules, request.BannerContent, request.RemoveBanner, request.BannerCrop,
                request.CoverContent, request.RemoveCover, request.CoverCrop, request.CoverColor),
            cancellationToken);
        await hub.Clients.All.ServerInfoChanged(
            PublicServerInfo.Create(await serverInfo.GetAsync(cancellationToken), media.Enabled));
        return Results.Ok(ToContract(result));
    }

    private static string Token(HttpContext context)
    {
        return AccessCredentials.BearerToken(context.Request)
               ?? throw new ConnectionSecurityException("Administrator authentication is required.",
                   ApiErrorCodes.Forbidden);
    }

    private static ServerAppearanceDto ToContract(ServerAppearanceRecord appearance)
    {
        return new ServerAppearanceDto(appearance.Version, appearance.LightAccentColor, appearance.DarkAccentColor,
            appearance.Description,
            appearance.Rules, PublicServerInfo.BannerUrl(appearance), appearance.BannerCrop,
            PublicServerInfo.CoverUrl(appearance), appearance.CoverCrop, appearance.CoverColor);
    }
}
