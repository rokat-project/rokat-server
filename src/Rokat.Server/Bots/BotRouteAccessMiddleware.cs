using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Channels;
using Rokat.Application.Security;
using Rokat.Infrastructure.Bots;
using Rokat.Infrastructure.Persistence;
using ChannelPermission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Bots;

/// <summary>Restricts machine bearers to an explicit API surface and their current channel grant.</summary>
public sealed class BotRouteAccessMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, IBotAccessStore bots, IChannelAuthorizationStore permissions,
        RokatDbContext database)
    {
        if (context.Request.Path.StartsWithSegments("/api/v1/bot-forms") ||
            context.Request.Path.StartsWithSegments("/api/v1/bot-components") ||
            context.Request.Path.StartsWithSegments("/api/v1/bot-selections") ||
            context.Request.Path.StartsWithSegments("/api/v1/bot-installations") ||
            context.Request.Path.StartsWithSegments("/api/v1/bot-command-roles") ||
            context.Request.Path.StartsWithSegments("/api/v1/bot-messages") ||
            context.Request.Path.StartsWithSegments("/api/v1/bots") ||
            context.Request.Path.StartsWithSegments("/api/v1/bot-interactions") ||
            context.Request.Path.StartsWithSegments("/api/v1/admin/integrations") ||
            context.Request.Path.StartsWithSegments("/api/v1/admin/integration-installations"))
            context.Response.Headers.CacheControl = "no-store";
        if (context.Items[typeof(SessionPrincipal)] is not SessionPrincipal { IsBot: true } actor)
        {
            await next(context);
            return;
        }

        context.Response.Headers.CacheControl = "no-store";
        if (context.Request.Path.StartsWithSegments("/hubs/v1/bots"))
        {
            await next(context);
            return;
        }

        var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? string.Empty;
        if (context.GetEndpoint()?.Metadata.GetMetadata<BotRuntimeEndpointAccess>() is not null)
        {
            await next(context);
            return;
        }

        var read = HttpMethods.IsGet(context.Request.Method);
        var scope = route switch
        {
            "/api/v1/channels/{channelId:guid}/messages" => read ? "messages.read" : "messages.send",
            "/api/v1/channels/{channelId:guid}/events" => read ? "messages.read" : null,
            "/api/v1/channels/{channelId:guid}/messages/{messageId:guid}" => read ? "messages.read" : "messages.write",
            "/api/v1/channels/{channelId:guid}/messages/{messageId:guid}/reactions" => read ? null : "reactions.write",
            _ => null
        };
        if (scope is null || !Guid.TryParse(context.Request.RouteValues["channelId"]?.ToString(), out var channelId))
            throw new TextChannelException("Forbidden", "This API is not available to bot sessions.");
        var grant = await bots.RequireRuntimeAsync(BotPrincipal.FromSession(actor), context.RequestAborted);
        var allowed = scope == "messages.write"
            ? grant.Permissions.Contains("messages.send") || grant.Permissions.Contains("messages.moderate")
            : grant.Permissions.Contains(scope);
        if (!allowed || !await BotResourceAccess.ChannelAllowedAsync(database,
                await database.BotInstallations.AsNoTracking()
                    .SingleAsync(x => x.Id == grant.InstallationId, context.RequestAborted), channelId,
                context.RequestAborted))
            throw new TextChannelException("BotPermissionNotGranted", "The integration has no grant for this action.");
        var access = await permissions.GetEffectiveAsync(actor.UserId, channelId, context.RequestAborted);
        if (!access.Has(ChannelPermission.ViewChannel))
            throw new TextChannelException("Forbidden", "The channel is unavailable.");
        await next(context);
    }
}
