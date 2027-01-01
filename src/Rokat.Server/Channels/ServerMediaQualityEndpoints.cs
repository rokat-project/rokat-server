using Microsoft.AspNetCore.SignalR;
using Rokat.Application.Media;
using Rokat.Application.Operations;
using Rokat.Server.Realtime;
using Rokat.Server.Security;

namespace Rokat.Server.Channels;

/// <summary>Exposes current media ceilings and separately authenticated administrator updates with live invalidation.</summary>
public static class ServerMediaQualityEndpoints
{
    public static void MapServerMediaQualityEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/media-quality",
            async (HttpContext context, ServerMediaQualityService service, CancellationToken ct) =>
                Results.Ok(await service.ReadAsync(Token(context), ct)));
        endpoints.MapGet("/api/v1/admin/media-quality",
            async (HttpContext context, ServerMediaQualityService service, CancellationToken ct) =>
                Results.Ok(await service.ReadAdministratorAsync(Token(context), ct)))
            .WithMetadata(new AdministrationEndpointAccess("media"));
        endpoints.MapPut("/api/v1/admin/media-quality", async (HttpContext context, ServerMediaQualityService service,
            MediaRuntimeReconciler media, IHubContext<AppHub, IAppClient> hub, ILoggerFactory logs,
            ServerInfoService serverInfo, MediaOptions options, CancellationToken ct) =>
        {
            var request = await context.Request.ReadFromJsonAsync<UpdateServerMediaQualityRequest>(ct)
                          ?? throw new ArgumentException("A request is required.");
            ApiProblemResults.SetRequestId(context, request.RequestId);
            var result = await service.UpdateAsync(Token(context), request, ct);
            // Runtime reconciliation remains retryable if SFU is temporarily unavailable after the database commit.
            try
            {
                await media.RunOnceAsync(cancellationToken: ct);
            }
            catch (MediaAccessException exception)
            {
                logs.CreateLogger("MediaQuality").LogWarning(exception, "Media quality revocations will retry.");
            }

            await hub.Clients.All.MediaQualityChanged(result);
            await hub.Clients.All.ServerInfoChanged(PublicServerInfo.Create(await serverInfo.GetAsync(ct),
                options.Enabled));
            return Results.Ok(result);
        }).WithMetadata(new AdministrationEndpointAccess("media"));
    }

    private static string Token(HttpContext context)
    {
        return AccessCredentials.BearerToken(context.Request)
               ?? string.Empty;
    }
}
