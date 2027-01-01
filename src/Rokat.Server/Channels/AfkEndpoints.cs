using Microsoft.AspNetCore.SignalR;
using Rokat.Application.Media;
using Rokat.Server.Realtime;
using Rokat.Server.Security;

namespace Rokat.Server.Channels;

/// <summary>Exposes silent placement and separately authenticated AFK configuration without media grants.</summary>
public static class AfkEndpoints
{
    public static void MapAfkEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/afk",
            async (HttpContext context, AfkService service, CancellationToken ct) =>
                Results.Ok(await service.GetStateAsync(Token(context), ct)));
        endpoints.MapPost("/api/v1/afk/enter", async (HttpContext context, AfkService service, CancellationToken ct) =>
        {
            var request = await context.Request.ReadFromJsonAsync<EnterAfkRequest>(ct) ??
                          throw new ArgumentException("A request is required.");
            if (request.RequestId == Guid.Empty || request.ChannelId == Guid.Empty)
                throw new ArgumentException("Invalid AFK entry.");
            ApiProblemResults.SetRequestId(context, request.RequestId);
            if (request.ExpectedExistingSessionId == Guid.Empty)
                throw new ArgumentException("Invalid existing media session.");
            return Results.Ok(await service.EnterAsync(Token(context), request.ChannelId,
                request.ExpectedExistingSessionId, ct));
        });
        endpoints.MapGet("/api/v1/admin/afk",
            async (HttpContext context, AfkService service, CancellationToken ct) =>
                Results.Ok(await service.ReadAdministratorAsync(Token(context), ct)))
            .WithMetadata(new AdministrationEndpointAccess("media"));
        endpoints.MapPut("/api/v1/admin/afk",
            async (HttpContext context, AfkService service, IHubContext<AppHub, IAppClient> hub,
                CancellationToken ct) =>
            {
                var request = await context.Request.ReadFromJsonAsync<UpdateAfkSettingsRequest>(ct) ??
                              throw new ArgumentException("A request is required.");
                ApiProblemResults.SetRequestId(context, request.RequestId);
                var settings = await service.UpdateAsync(Token(context), request, ct);
                await hub.Clients.All.AfkSettingsChanged(settings);
                return Results.Ok(settings);
            }).WithMetadata(new AdministrationEndpointAccess("media"));
    }

    private static string Token(HttpContext context)
    {
        return AccessCredentials.BearerToken(context.Request)
               ?? string.Empty;
    }
}
