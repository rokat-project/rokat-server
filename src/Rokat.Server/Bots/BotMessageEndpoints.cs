using Microsoft.AspNetCore.Mvc;
using Rokat.Application.Bots;
using Rokat.Server.Security;

namespace Rokat.Server.Bots;

/// <summary>Maps V1 messages and callback controls.</summary>
public static class BotMessageEndpoints
{
    public static void MapBotMessageEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var runtime = endpoints.MapGroup("").WithMetadata(BotRuntimeEndpointAccess.Instance);
        runtime.MapPost("/api/v1/bots/channels/{channelId:guid}/messages", async (HttpContext ctx, Guid channelId,
            BotMessageSendRequest request, IBotInteractionService service, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(ctx, request.RequestId);
            return Results.Ok(await service.SendMessageAsync(BotRuntimeEndpoints.RequireBot(ctx), channelId, request,
                ct));
        });
        runtime.MapPatch("/api/v1/bots/channels/{channelId:guid}/messages/{messageId:guid}", async (HttpContext ctx,
            Guid channelId,
            Guid messageId, BotMessageEditRequest request, IBotInteractionService service, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(ctx, request.RequestId);
            return Results.Ok(await service.EditMessageAsync(BotRuntimeEndpoints.RequireBot(ctx), channelId, messageId,
                request, ct));
        });
        endpoints.MapPost("/api/v1/bot-components/invoke", async (HttpContext ctx, BotComponentInvokeRequest request,
            IBotInteractionService service, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(ctx, request.RequestId);
            var result =
                await service.InvokeComponentAsync(RokatAccessAuthenticationHandler.RequirePrincipal(ctx), request, ct);
            ApiProblemResults.SetOperationId(ctx, result.OperationId);
            return Results.Ok(result);
        });
        runtime.MapDelete("/api/v1/bots/channels/{channelId:guid}/messages/{messageId:guid}", async (HttpContext ctx,
            Guid channelId,
            Guid messageId, [FromBody] BotMessageDeleteRequest request, IBotInteractionService service,
            CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(ctx, request.RequestId);
            return Results.Ok(await service.DeleteMessageAsync(BotRuntimeEndpoints.RequireBot(ctx), channelId,
                messageId, request, ct));
        });
    }
}
