using Rokat.Application.Bots;
using Rokat.Application.Channels;
using Rokat.Application.Operations;
using Rokat.Server.Channels;
using Rokat.Server.Security;

namespace Rokat.Server.Bots;

/// <summary>Maps addressed human command calls and the machine's isolated private command recovery surface.</summary>
public static class BotRuntimeEndpoints
{
    public static void MapBotRuntimeEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var runtime = endpoints.MapGroup("").WithMetadata(BotRuntimeEndpointAccess.Instance);
        endpoints.MapBotMessageEndpoints();
        endpoints.MapBotNativeInteractionEndpoints();
        endpoints.MapGet("/api/v1/channels/{channelId:guid}/bot-commands", async (HttpContext context,
                Guid channelId, IBotInteractionService service, CancellationToken ct) =>
            Results.Ok(await service.GetCommandsAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context),
                channelId, ct)));
        endpoints.MapPost("/api/v1/bot-interactions", async (HttpContext context, BotInteractionRequest request,
            IBotInteractionService service, ApiProtection protection, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(context, request.RequestId);
            if (!protection.TryConsume("bot.incoming-commands", request.InstallationId.ToString("D"), 120, 20))
            {
                context.Response.Headers.RetryAfter = "1";
                return ApiProblemResults.From(
                    new TextChannelException("RateLimited", "The bot command budget is exhausted."), context);
            }

            var result =
                await service.InvokeAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context), request, ct);
            ApiProblemResults.SetOperationId(context, result.OperationId);
            return Results.Ok(result);
        });
        endpoints.MapGet("/api/v1/bot-interactions/{id:guid}", async (HttpContext context, Guid id,
            IBotInteractionService service, CancellationToken ct) =>
        {
            var result =
                await service.GetForUserAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context), id, ct);
            ApiProblemResults.SetOperationId(context, result.OperationId);
            return Results.Ok(result);
        });
        endpoints.MapPost("/api/v1/bot-interactions/{id:guid}/cancel", async (HttpContext context, Guid id,
            BotInteractionCancelRequest request, IBotInteractionService service, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(context, request.RequestId);
            var result =
                await service.RequestCancellationAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context), id,
                    request, ct);
            ApiProblemResults.SetOperationId(context, result.OperationId);
            return Results.Ok(result);
        });
        runtime.MapPost("/api/v1/bots/interactions/{id:guid}/progress", async (HttpContext context, Guid id,
            BotInteractionProgressRequest request, IBotInteractionService service, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(context, request.RequestId);
            var result = await service.UpdateProgressAsync(RequireBot(context), id, request, ct);
            ApiProblemResults.SetOperationId(context, result.OperationId);
            return Results.Ok(result);
        });
        runtime.MapPost("/api/v1/bots/interactions/{id:guid}/cancellation", async (HttpContext context, Guid id,
            BotInteractionCancellationAckRequest request, IBotInteractionService service, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(context, request.RequestId);
            var result = await service.AcknowledgeCancellationAsync(RequireBot(context), id, request, ct);
            ApiProblemResults.SetOperationId(context, result.OperationId);
            return Results.Ok(result);
        });
        runtime.MapGet("/api/v1/bots/bootstrap", async (HttpContext context, IBotAccessStore access,
            IBotInstallationService installations, IBotInteractionService interactions, TextChannelService text,
            TimeProvider clock, ServerRuntimeSettingsControl runtimeSettings, CancellationToken ct) =>
        {
            var principal = RequireBot(context);
            var current = await access.RequireCurrentAsync(principal, ct);
            var me = await installations.GetSelfAsync(principal, ct);
            var grantedChannels = (await text.GetChannelsAsync(principal.UserId, ct))
                .Where(channel => current.Channels.Contains(channel.Id) && channel.Type == TextChannelKind.Text)
                .ToArray();
            var channels = grantedChannels.Select(channel => ChannelContractMapper.ToContract(channel) with
            {
                CanRead = current.Permissions.Contains(BotPermissions.MessagesRead),
                CanSend = current.Permissions.Contains(BotPermissions.MessagesSend) && channel.CanSend
            }).ToArray();
            var watermarks = current.Permissions.Contains(BotPermissions.MessagesRead)
                ? grantedChannels.ToDictionary(channel => channel.Id, channel => channel.EventSequence)
                : new Dictionary<Guid, long>();
            var snapshot = await interactions.GetSnapshotAsync(principal, ct);
            return Results.Ok(new BotBootstrapDto(me, channels, me.Installation.Manifest.Commands,
                watermarks, snapshot.CurrentSequence, clock.GetUtcNow(), ServerVersion: me.ServerVersion,
                ApiVersion: me.ApiVersion, Features: BotFeatures.All, Limits: new BotLimitsDto(),
                ServerTimeZone: runtimeSettings.Current.DefaultBotTimeZone));
        });
        runtime.MapGet("/api/v1/bots/interactions/{id:guid}", async (HttpContext context, Guid id,
            IBotInteractionService service, CancellationToken ct) =>
        {
            var result = await service.GetForBotAsync(RequireBot(context), id, ct);
            ApiProblemResults.SetOperationId(context, result.OperationId);
            return Results.Ok(result);
        });
        runtime.MapPost("/api/v1/bots/interactions/{id:guid}/response", async (HttpContext context, Guid id,
            BotInteractionResponseRequest request, IBotInteractionService service, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(context, request.RequestId);
            var result = await service.RespondAsync(RequireBot(context), id, request, ct);
            ApiProblemResults.SetOperationId(context, result.OperationId);
            return Results.Ok(result);
        });
    }

    internal static BotPrincipal RequireBot(HttpContext context)
    {
        return context.Items.TryGetValue(typeof(BotPrincipal), out var value) && value is BotPrincipal principal
            ? principal
            : throw new TextChannelException("Forbidden", "A bot session is required.");
    }
}
