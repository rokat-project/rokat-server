using Microsoft.AspNetCore.SignalR;
using Rokat.Application.Channels;
using Rokat.Infrastructure.Bots;
using Rokat.Server.Realtime;
using Rokat.Server.Security;

namespace Rokat.Server.Bots;

/// <summary>Publishes bot-owned typing to the same private, currently authorized channel audience as ordinary typing.</summary>
public static class BotResourceTypingEndpoints
{
    public static void MapBotTypingEndpoint(this RouteGroupBuilder routes)
    {
        routes.MapPost("/channels/{channelId:guid}/typing", async (HttpContext c, Guid channelId, TypingRequest r,
            EfBotResourceService resources, TextChannelService text, IChannelAuthorizationStore authorization,
            ChannelSubscriptionRegistry subscriptions, RealtimeAudienceService audience, BotEphemeralTypingState typing,
            IHubContext<AppHub> hub, ApiProtection budget, TimeProvider clock, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(c, r.RequestId);
            var actor = BotRuntimeEndpoints.RequireBot(c);
            if (r.RequestId == Guid.Empty || r.ChannelId != channelId)
                throw new TextChannelException("InvalidRequest", "The typing request is invalid.");
            await resources.AuthorizeAsync(actor, "messages.send", channelId, null, ct);
            if (await text.GetChannelAsync(actor.UserId, channelId, ct) is not { CanSend: true, CanRead: true })
                throw new TextChannelException("Forbidden", "Typing is unavailable in this channel.");
            if (!budget.TryConsume("bot.typing", actor.InstallationId.ToString("N"), 20, 10))
            {
                c.Response.Headers.RetryAfter = "1";
                return Results.StatusCode(429);
            }

            var now = clock.GetUtcNow();
            var evt = new TypingEvent(Guid.NewGuid(), channelId, now.ToUnixTimeMilliseconds(), actor.UserId,
                await authorization.GetDisplayNameAsync(actor.UserId, ct) ?? "", r.IsTyping, now.AddSeconds(5));
            typing.Observe(evt);
            var candidates = subscriptions.GetSubscribers(channelId);
            var admission = await audience.CheckAsync(
                (RealtimeAudienceSession[])[.. candidates.Select(x => new RealtimeAudienceSession(x.SessionId, x.UserId))], [channelId], ct);
            var clients = candidates.Where(x =>
                    admission.UsableSessions.Contains(new RealtimeAudienceSession(x.SessionId, x.UserId)) &&
                    admission.GetPermissions(x.UserId, channelId).Has(Domain.Channels.ChannelPermission.ViewChannel))
                .Select(x => x.ConnectionId).ToArray();
            await hub.Clients.Clients(clients).SendAsync(nameof(IAppClient.Typing), evt, ct);
            return Results.Ok(evt);
        });
    }
}
