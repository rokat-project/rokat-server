using Rokat.Application.Security;
using Rokat.Contracts;
using Rokat.Infrastructure.Operations;
using Permission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Security;

/// <summary>Exposes the announcement feed and its channel settings.</summary>
public static class NewsEndpoints
{
    public static void MapNewsEndpoints(this IEndpointRouteBuilder api, IEndpointRouteBuilder admin)
    {
        api.MapGet("/api/v1/news", ReadAsync);

        admin.MapPut("/api/v1/admin/channels/{channelId:guid}/announcement", SetAnnouncementAsync)
            .WithMetadata(new AdministrationEndpointAccess(RequiredPermission: Permission.ManageServerSettings));
    }

    private static async Task<IResult> ReadAsync(HttpContext context, long? before, NewsFeedReader reader,
        CancellationToken cancellationToken)
    {
        if (before is <= 0) throw new ArgumentException("The news cursor is invalid.", nameof(before));
        var user = RequireProfile(context);
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(await reader.ReadAsync(user.UserId, before, cancellationToken));
    }

    private static async Task<IResult> SetAnnouncementAsync(HttpContext context, Guid channelId,
        ChannelAnnouncementSettingsDto request, NewsSettingsStore settings, CancellationToken cancellationToken)
    {
        var actor = context.Items[typeof(AdministrationPrincipal)] as AdministrationPrincipal ??
                    throw new SessionRevokedException();
        return Results.Ok(await settings.SetAnnouncementAsync(actor, channelId, request.IsAnnouncement,
            cancellationToken));
    }

    private static SessionPrincipal RequireProfile(HttpContext context)
    {
        var actor = RokatAccessAuthenticationHandler.RequirePrincipal(context);
        return actor.IsBot
            ? throw new ConnectionSecurityException("A profile session is required.", ApiErrorCodes.Forbidden)
            : actor;
    }
}
