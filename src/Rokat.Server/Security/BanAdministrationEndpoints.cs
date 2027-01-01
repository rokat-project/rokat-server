using Rokat.Application.Security;
using Rokat.Contracts;
using Permission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Security;

/// <summary>Maps administrator ban listing, creation, revocation, and fingerprint routes.</summary>
public static class BanAdministrationEndpoints
{
    public static void MapBanAdministrationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(ProtocolConstants.AdminBansPath,
            async (HttpContext context, IBanManagement service, CancellationToken ct) =>
            {
                var now = DateTimeOffset.UtcNow;
                var snapshots = await service.ListAsync(ct);
                var owner = Principal(context).IsCreator;
                return Results.Ok(snapshots.Where(snapshot => owner || snapshot.UserId.HasValue)
                    .Select(snapshot => ToDto(snapshot, now, owner)));
            }).WithMetadata(new AdministrationEndpointAccess("bans"));
        endpoints.MapPost("/api/v1/admin/profiles/{userId:guid}/kick",
            async (Guid userId, HttpContext context, ProfileKickService service, CancellationToken ct) =>
            {
                var request = await context.Request.ReadFromJsonAsync<ProfileKickRequest>(ct)
                              ?? throw new ArgumentException("The kick request is required.");
                if (request.UserId != userId) throw new ArgumentException("The profile identity does not match.");
                ApiProblemResults.SetRequestId(context, request.RequestId);
                var principal = Principal(context);
                await PostCommitModerationLogging.RunAsync(context, "ProfileKick", () =>
                    service.KickAsync(new ProfileKickCommand(request.RequestId, userId, principal.SessionId), ct));
                return Results.NoContent();
            }).WithMetadata(new AdministrationEndpointAccess("members", Permission.KickMembers));

        endpoints.MapPost(ProtocolConstants.AdminBansPath, async (HttpContext context, IBanManagement service,
            IRealtimeConnectionRegistry realtime,
            Application.Media.IMediaSessionStore media, CancellationToken ct) =>
        {
            var request = await context.Request.ReadFromJsonAsync<CreateBanRequest>(ct)
                          ?? throw new ArgumentException("The ban request is required.");
            request.Validate();
            ApiProblemResults.SetRequestId(context, request.RequestId);
            var principal = Principal(context);
            var result = await service.CreateAsync(new CreateBanCommand(request.RequestId, request.UserId, null,
                null, request.ExpiresAt, request.Reason, principal.UserId, true,
                ActorSessionId: principal.SessionId), DateTimeOffset.UtcNow, ct);
            await PostCommitModerationLogging.RunAsync(context, "BanSessionRevocation", () =>
                BanSessionRevocation.RevokeAsync(request.RequestId, result, realtime, media));
            var snapshot = await service.GetAsync(result.BanId, ct)
                           ?? throw new ConnectionSecurityException("The ban was not found.", "InternalError");
            return Results.Ok(ToDto(snapshot, DateTimeOffset.UtcNow, principal.IsCreator));
        }).WithMetadata(new AdministrationEndpointAccess("bans"));

        endpoints.MapPost(ProtocolConstants.AdminBanRevokePath,
            async (Guid id, HttpContext context, IBanManagement service, IRealtimeConnectionRegistry realtime,
                CancellationToken ct) =>
            {
                var request = await context.Request.ReadFromJsonAsync<RevokeBanRequest>(ct)
                              ?? throw new ArgumentException("The revoke request is required.");
                if (request.RequestId == Guid.Empty || id == Guid.Empty)
                    throw new ArgumentException("RequestId and ban identity are required.");
                ApiProblemResults.SetRequestId(context, request.RequestId);
                var principal = Principal(context);
                var revoked = await service.RevokeAsync(new RevokeBanCommand(request.RequestId, id, principal.UserId, principal.SessionId),
                    DateTimeOffset.UtcNow,
                    ct);
                var snapshot = await service.GetAsync(id, revoked ? CancellationToken.None : ct)
                               ?? throw new ConnectionSecurityException("The ban was not found.", "InternalError");
                if (revoked && snapshot.UserId is { } userId)
                    await realtime.NotifyModerationAsync(userId,
                        new MemberModerationNotice(request.RequestId, [MemberModerationNoticeKind.ServerBanLifted]),
                        CancellationToken.None);
                return Results.Ok(ToDto(snapshot, DateTimeOffset.UtcNow, principal.IsCreator));
            }).WithMetadata(new AdministrationEndpointAccess("bans"));

    }

    private static AdministrationPrincipal Principal(HttpContext context)
    {
        return context.Items[typeof(AdministrationPrincipal)] as AdministrationPrincipal ??
               throw new SessionRevokedException();
    }

    private static BanDto ToDto(BanSnapshot snapshot, DateTimeOffset now, bool owner = true)
    {
        var devices = snapshot.Devices.Select(device => new BannedDeviceDto(device.Id, device.ProfileDeviceId,
            new HardwareFingerprintDto((HardwarePlatform)device.Platform, (HardwareComponentDto[])[.. device.DisplayComponents.Select(pair =>
                new HardwareComponentDto(ParseComponentKind(pair.Key), pair.Value))]))).ToArray();
        return new BanDto(snapshot.Id, snapshot.UserId, owner ? snapshot.IpAddress : null, owner ? devices : [],
            snapshot.ExpiresAt, snapshot.RevokedAt, snapshot.IsActive(now), owner ? snapshot.IpAddressCount : 0,
            snapshot.DisplayName, snapshot.Reason);
    }

    private static Contracts.Security.HardwareComponentKind ParseComponentKind(string value)
    {
        return HardwareFingerprintPolicy.ParseKind(value);
    }
}
