using Rokat.Application.Security;
using Rokat.Server.Configuration;

namespace Rokat.Server.Security;

/// <summary>Exposes owner-authenticated creation, statistics and revocation of tracked connection references.</summary>
public static class ConnectionLinkEndpoints
{
    private const string Path = "/api/v1/admin/connection-links";

    public static void MapConnectionLinkEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(Path,
            async (HttpContext context, ConnectionLinkService service, RokatOptions options, int? page,
                CancellationToken ct) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.Ok(await service.ListAsync(new Uri(options.PublicServerUrl), RequireToken(context),
                    page ?? 0, ct));
            }).WithMetadata(new AdministrationEndpointAccess("connection"));
        endpoints.MapPost(Path,
            async (HttpContext context, ConnectionLinkService service, RokatOptions options, CancellationToken ct) =>
            {
                var request = await context.Request.ReadFromJsonAsync<CreateConnectionLinkRequest>(ct)
                              ?? throw new ArgumentException("A request is required.");
                ApiProblemResults.SetRequestId(context, request.RequestId);
                context.Response.Headers.CacheControl = "no-store";
                return Results.Ok(await service.CreateAsync(new Uri(options.PublicServerUrl), RequireToken(context),
                    request, ct));
            }).WithMetadata(new AdministrationEndpointAccess("connection"));
        endpoints.MapPost(Path + "/{id:guid}/revoke",
            async (Guid id, HttpContext context, ConnectionLinkService service, CancellationToken ct) =>
            {
                var request = await context.Request.ReadFromJsonAsync<RevokeConnectionLinkRequest>(ct);
                ApiRequestReader.RequireRequestId(context, request?.RequestId ?? Guid.Empty);
                await service.RevokeAsync(RequireToken(context), id, ct);
                return Results.NoContent();
            }).WithMetadata(new AdministrationEndpointAccess("connection"));
    }

    private static string RequireToken(HttpContext context)
    {
        return AccessCredentials.BearerToken(context.Request) ?? throw new SessionExpiredException();
    }
}
