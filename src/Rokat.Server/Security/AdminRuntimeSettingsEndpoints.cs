using Microsoft.AspNetCore.SignalR;
using Rokat.Application.Media;
using Rokat.Server.Realtime;
using Rokat.Application.Operations;
using Rokat.Application.Security;
using Rokat.Contracts.Operations;
using Rokat.Infrastructure.Media;
using Rokat.Infrastructure.Bots;
using Rokat.Server.Bots;

namespace Rokat.Server.Security;

/// <summary>Exposes live limits and their currently allocated media capacity to server administrators.</summary>
public static class AdminRuntimeSettingsEndpoints
{
    public static void MapAdminRuntimeSettingsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(ProtocolConstants.AdminRuntimeSettingsPath)
            .RequireAuthorization("rokat-admin")
            .WithMetadata(new AdministrationEndpointAccess(RequiredPermission:
                Rokat.Domain.Channels.ChannelPermission.ManageServerSettings));
        group.MapGet("", ReadAsync);
        group.MapPut("", UpdateAsync);
    }

    private static async Task<IResult> ReadAsync(HttpContext context, IAdminRuntimeSettingsStore store,
        ServerRuntimeSettingsDefaults bounds, MediaRuntimeState media, BotInstallationOptions bots,
        CancellationToken cancellationToken)
    {
        var current = await store.GetAsync(Session(context), cancellationToken);
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(ToDto(current, bounds, media, bots));
    }

    private static async Task<IResult> UpdateAsync(HttpContext context, UpdateAdminRuntimeSettingsRequest request,
        IAdminRuntimeSettingsStore store, ServerRuntimeSettingsDefaults bounds, MediaRuntimeState media,
        BotInstallationOptions bots, ServerInfoService serverInfo, MediaOptions mediaOptions,
        IHubContext<AppHub, IAppClient> hub, CancellationToken cancellationToken)
    {
        ApiRequestReader.RequireRequestId(context, request.RequestId);
        var updated = await store.UpdateAsync(Session(context), new UpdateRuntimeSettingsCommand(request.RequestId,
            request.ExpectedVersion, request.MaximumVoiceParticipantsPerRoom, request.MaximumActiveVoiceRooms,
            request.MaximumActiveVoicePeers, request.MaximumActiveForumTopics, request.DefaultBotTimeZone),
            cancellationToken);
        if (updated.Version != request.ExpectedVersion)
            await hub.Clients.All.ServerInfoChanged(PublicServerInfo.Create(
                await serverInfo.GetAsync(cancellationToken), mediaOptions.Enabled));
        return Results.Ok(ToDto(updated, bounds, media, bots));
    }

    private static AdminRuntimeSettingsDto ToDto(RuntimeSettingsValues settings, ServerRuntimeSettingsDefaults bounds,
        MediaRuntimeState media, BotInstallationOptions bots)
    {
        var (activeRooms, activePeers) = media.ReadActiveCapacity();
        var origin = IncomingWebhookEndpoints.ExternalOrigin(bots);
        return new AdminRuntimeSettingsDto(settings.Version, settings.MaximumVoiceParticipantsPerRoom,
            bounds.VoiceRoomCapacity, settings.MaximumActiveVoiceRooms, settings.MaximumActiveVoicePeers,
            activeRooms, activePeers, settings.MaximumActiveForumTopics, settings.DefaultBotTimeZone,
            origin is not null, origin?.GetLeftPart(UriPartial.Authority),
            bounds.MaximumVoiceRooms, bounds.MaximumVoicePeers);
    }

    private static Guid Session(HttpContext context) =>
        context.Items.TryGetValue(typeof(AdministrationPrincipal), out var principal) &&
        principal is AdministrationPrincipal current ? current.SessionId : throw new SessionRevokedException();
}
