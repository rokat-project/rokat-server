using Microsoft.AspNetCore.SignalR;
using Rokat.Application.Channels;
using Rokat.Application.Media;
using Rokat.Application.Network;
using Rokat.Application.Operations;
using Rokat.Application.Security;
using Rokat.Domain.Operations;
using Rokat.Domain.Security;
using Rokat.Server.Configuration;
using Rokat.Server.Realtime;

namespace Rokat.Server.Security;

/// <summary>Maps profile-authorized administration and server configuration routes.</summary>
public static class AdministrationEndpoints
{
    public static void MapAdministrationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/admin/access", async (HttpContext context, AdministrationService service,
            INetworkStore network, RokatOptions options, CancellationToken ct) =>
        {
            var access = await AdministrationRequestAuthorization.RequireCurrentAsync(context, service,
                AccessCredentials.BearerToken(context.Request) ?? "", ct);
            context.Response.Headers.CacheControl = "no-store";
            var permissions = (ChannelPermission)access.Permissions;
            if (!access.IsCreator && !AdministrationAccessPolicy.CanOpen("security", permissions))
                return Results.Ok(new AdministrationAccessDto(access.IsCreator, permissions));

            var policy = (await network.GetSettingsAsync(ct)).Options;
            Uri.TryCreate(options.PublicServerUrl, UriKind.Absolute, out var address);
            var visibility = NetworkOptionsPolicy.VisibilityWithoutPassword(policy.Enabled,
                policy.Recommendations, policy.Publication, address);
            return Results.Ok(new AdministrationAccessDto(access.IsCreator, permissions, visibility));
        }).WithMetadata(new AdministrationEndpointAccess(RequirePanel: false));
        endpoints.MapGet(ProtocolConstants.AdminConnectionLinkPath, ConnectionLinkAsync)
            .WithMetadata(new AdministrationEndpointAccess("connection"));
        endpoints.MapConnectionLinkEndpoints();
        endpoints.MapParticipantTechnicalInfoEndpoints();
        endpoints.MapGet("/api/v1/admin/logs",
            (long? after, Guid? streamId, Diagnostics.ServerLogBuffer logs, HttpContext context) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.Ok(logs.Read(Math.Max(0, after ?? 0), streamId));
            }).WithMetadata(new AdministrationEndpointAccess("diagnostics"));
        endpoints.MapPut(ProtocolConstants.AdminServerPasswordPath, ChangePasswordAsync)
            .WithMetadata(new AdministrationEndpointAccess("security"));
        endpoints.MapPut(ProtocolConstants.AdminServerNamePath, ChangeNameAsync)
            .WithMetadata(new AdministrationEndpointAccess("general"));
        endpoints.MapPost("/api/v1/admin/message-cleanup", ClearMessagesAsync)
            .WithMetadata(new AdministrationEndpointAccess("dataRetention"));
        endpoints.MapDataStorageEndpoints();
        Diagnostics.StorageCleanupDiagnosticsEndpoints.MapStorageCleanupDiagnosticsEndpoints(endpoints);
    }

    private static async Task<IResult> ConnectionLinkAsync(
        AdministrationService service, RokatOptions options, CancellationToken cancellationToken)
    {
        var link = await service.GetConnectionLinkAsync(new Uri(options.PublicServerUrl), cancellationToken);
        return Results.Ok(new ConnectionLinkResponse(link));
    }

    private static async Task<IResult> ChangePasswordAsync(
        HttpContext context, AdministrationService service, Network.NetworkChangePublisher network,
        CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<ServerPasswordChangeRequest>(cancellationToken);
        ApiRequestReader.RequireRequestId(context, request?.RequestId ?? Guid.Empty);
        if (request is null || request.Password?.Length > PasswordChangePolicy.MaximumLength)
            throw new ArgumentException("The server password is invalid.");

        var token = AccessCredentials.BearerToken(context.Request);
        if (string.IsNullOrWhiteSpace(token))
            throw new ConnectionSecurityException("Administrator authentication is required.",
                ApiErrorCodes.Forbidden);

        await service.ChangeServerPasswordAsync(
            new ChangeServerPasswordCommand(request.Password, request.RevokeExistingSessions, token),
            cancellationToken);
        await network.NotifyAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> ChangeNameAsync(
        HttpContext context, AdministrationService service, ServerInfoService serverInfo, MediaOptions media,
        IHubContext<AppHub, IAppClient> hub, CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<ServerNameChangeRequest>(cancellationToken);
        ApiRequestReader.RequireRequestId(context, request?.RequestId ?? Guid.Empty);
        if (request is null || string.IsNullOrWhiteSpace(request.Name) ||
            request.Name.Length > ServerSettings.MaximumNameLength)
            throw new ArgumentException("The server name is invalid.");
        var token = AccessCredentials.BearerToken(context.Request);
        if (string.IsNullOrWhiteSpace(token))
            throw new ConnectionSecurityException("Administrator authentication is required.",
                ApiErrorCodes.Forbidden);
        await service.RenameServerAsync(request.Name, token, cancellationToken);
        var info = await serverInfo.GetAsync(cancellationToken);
        await hub.Clients.All.ServerInfoChanged(PublicServerInfo.Create(info, media.Enabled));
        return Results.NoContent();
    }

    private static async Task<IResult> ClearMessagesAsync(HttpContext context, MessageCleanupRequest request,
        MessageHistoryCleanupService cleanup, CancellationToken cancellationToken)
    {
        ApiRequestReader.RequireRequestId(context, request.RequestId);
        var actor = context.Items[typeof(AdministrationPrincipal)] as AdministrationPrincipal
                    ?? throw new SessionRevokedException();
        return Results.Ok(await cleanup.ClearAsync(actor, request.OlderThanDays, request.Cutoff,
            cancellationToken));
    }
}
