using Rokat.Application.Bots;
using Rokat.Server.Security;

namespace Rokat.Server.Bots;

/// <summary>Maps addressed native bot presentation, private submissions and definition-scoped entity selection.</summary>
public static class BotNativeInteractionEndpoints
{
    public static void MapBotNativeInteractionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var runtime = endpoints.MapGroup("").WithMetadata(BotRuntimeEndpointAccess.Instance);
        runtime.MapPost("/api/v1/bots/interactions/{id:guid}/presentation", async (HttpContext context, Guid id,
            BotInteractionPresentationRequest request, IBotInteractionService service, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(context, request.RequestId);
            var result = await service.PresentAsync(BotRuntimeEndpoints.RequireBot(context), id, request, ct);
            ApiProblemResults.SetOperationId(context, result.OperationId);
            return Results.Ok(result);
        });
        endpoints.MapPost("/api/v1/bot-interactions/{id:guid}/submit", async (HttpContext context, Guid id,
            BotInteractionSubmitRequest request, IBotInteractionService service, ApiProtection protection,
            CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(context, request.RequestId);
            var actor = RokatAccessAuthenticationHandler.RequirePrincipal(context);
            if (!protection.TryConsume("bot.native-submissions", actor.UserId.ToString("D"), 120, 20))
            {
                context.Response.Headers.RetryAfter = "1";
                throw new Rokat.Application.Channels.TextChannelException("RateLimited",
                    "The native input budget is exhausted.");
            }

            var result = await service.SubmitInputAsync(actor, id, request, ct);
            ApiProblemResults.SetOperationId(context, result.OperationId);
            return Results.Ok(result);
        });
        endpoints.MapPost("/api/v1/bot-selections/query", async (HttpContext context,
            BotSelectionQueryRequest request, IBotInteractionService service, ApiProtection protection,
            CancellationToken ct) =>
        {
            var actor = RokatAccessAuthenticationHandler.RequirePrincipal(context);
            if (protection.TryConsume("bot.native-selections", actor.UserId.ToString("D"), 20, 5))
                return Results.Ok(await service.QuerySelectionsAsync(actor, request, ct));

            context.Response.Headers.RetryAfter = "1";
            throw new Rokat.Application.Channels.TextChannelException("RateLimited",
                "The native selector budget is exhausted.");
        });
    }
}
