using Rokat.Application.Channels;
using Rokat.Application.Security;
using Rokat.Server.Security;
using DomainPermission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Channels;

/// <summary>Exposes channel administration under current profile capabilities.</summary>
public static class AdministrationChannelEndpoints
{
    private sealed record AdministrationChannelsResponse(
        IEnumerable<ManagedChannelDto> Channels,
        IReadOnlyList<AdministrationUserRecord> Users,
        IEnumerable<ChannelRoleOverwriteDto> Overwrites,
        IEnumerable<AdministrationAuditDto> Audit,
        Guid? StartTextChannelId);

    private static AdministrationAuditDto ToAudit(AdministrationAuditRecord entry) =>
        new(entry.Id, entry.ActorId, entry.Action, entry.TargetId, entry.CreatedAt, entry.ActorName, entry.TargetName,
            entry.RelatedName)
        {
            Changes = entry.Changes?.Select(change =>
                new AdministrationAuditChangeDto(change.Field, change.Before, change.After)).ToArray()
        };

    public static IEndpointRouteBuilder MapAdministrationChannelEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPut("/api/v1/admin/channels/{channelId:guid}/voice-settings", async (HttpContext context,
            Guid channelId,
            [Microsoft.AspNetCore.Mvc.FromServices]
            AdministrationService administration,
            [Microsoft.AspNetCore.Mvc.FromServices]
            Application.Media.IVoiceChannelSettingsStore store, CancellationToken ct) =>
        {
            var principal = await administration.AuthenticateSectionAsync(Token(context), "channels", cancellationToken: ct);
            var request = await context.Request.ReadFromJsonAsync<UpdateVoiceChannelSettingsRequest>(ct)
                          ?? throw new ArgumentException("A request is required.");
            ApiProblemResults.SetRequestId(context, request.RequestId);
            var command = new Application.Media.UpdateVoiceChannelSettingsCommand(request.RequestId,
                channelId,
                request.MaxParticipants, request.ExpectedVersion, request.MicrophoneBitrateKbps);
            var result = await store.UpdateAdministratorAsync(principal.SessionId, command, ct);
            return Results.Ok(new VoiceChannelSettingsDto(result.ChannelId, result.MaxParticipants, result.Version,
                result.MicrophoneBitrateKbps, result.EffectiveMicrophoneBitrateKbps,
                result.MaximumMicrophoneBitrateKbps, result.VoiceRoomCapacity,
                result.MaximumVoiceParticipantsPerRoom));
        }).WithMetadata(new AdministrationEndpointAccess("channels"));
        const string root = "/api/v1/admin";
        endpoints.MapGet(root + "/channel-roles",
                async (HttpContext c, AdministrationChannelService s, CancellationToken ct) =>
                    Results.Ok((await s.GetChannelRolesAsync(Token(c), ct)).Select(ChannelContractMapper.ToContract)))
            .WithMetadata(new AdministrationEndpointAccess("channelAccess"));
        endpoints.MapGet(root + "/channels",
            async (HttpContext c, AdministrationChannelService s, CancellationToken ct) =>
            {
                var snapshot = await s.ReadAsync(Token(c), ct);
                return Results.Ok(new AdministrationChannelsResponse(
                    snapshot.Channels.Select(ChannelContractMapper.ToManagedContract), snapshot.Users,
                    snapshot.Overwrites.Select(Overwrite), snapshot.Audit.Select(ToAudit), snapshot.StartTextChannelId));
            });
        endpoints.MapGet(ProtocolConstants.AdminStartTextChannelPath,
                async (HttpContext c, AdministrationChannelService s, CancellationToken ct) => Results.Ok(
                    new ServerStartTextChannelResponse(await s.GetStartTextChannelIdAsync(Token(c), ct))))
            .WithMetadata(new AdministrationEndpointAccess("channels"));
        endpoints.MapPut(ProtocolConstants.AdminStartTextChannelPath,
            async (HttpContext c, AdministrationChannelService s, CancellationToken ct) =>
            {
                var r = await ReadAsync<ServerStartTextChannelChangeRequest>(c, x => x.RequestId, ct);
                await s.SetStartTextChannelAsync(Token(c), r.StartTextChannelId, ct);
                return Results.Ok(new ServerStartTextChannelResponse(r.StartTextChannelId));
            }).WithMetadata(new AdministrationEndpointAccess("channels"));
        endpoints.MapGet(root + "/roles", async (HttpContext c, AdministrationChannelService s, CancellationToken ct) =>
                Results.Ok((await s.GetRolesAsync(Token(c), ct)).Select(ChannelContractMapper.ToContract)))
            .WithMetadata(new AdministrationEndpointAccess("roles"));
        endpoints.MapPost(root + "/roles",
            async (HttpContext c, AdministrationChannelService s, CancellationToken ct) =>
            {
                var r = await ReadAsync<CreateRoleRequest>(c, x => x.RequestId, ct);
                return Results.Ok(ChannelContractMapper.ToContract(await s.CreateRoleAsync(Token(c), r.Name,
                    (DomainPermission)r.Permissions,
                    r.Position, r.Color, ct)));
            }).WithMetadata(new AdministrationEndpointAccess("roles"));
        endpoints.MapPut(root + "/roles/{roleId:guid}",
            async (HttpContext c, Guid roleId, AdministrationChannelService s, CancellationToken ct) =>
            {
                var r = await ReadAsync<UpdateRoleRequest>(c, x => x.RequestId, ct);
                Match(roleId, r.RoleId);
                return Results.Ok(ChannelContractMapper.ToContract(await s.UpdateRoleAsync(Token(c), roleId, r.Name,
                    (DomainPermission)r.Permissions, r.ExpectedVersion, r.Position, r.Color, ct)));
            }).WithMetadata(new AdministrationEndpointAccess("roles"));
        endpoints.MapDelete(root + "/roles/{roleId:guid}",
            async (HttpContext c, Guid roleId, AdministrationChannelService s, CancellationToken ct) =>
            {
                var r = await ReadAsync<DeleteRoleRequest>(c, x => x.RequestId, ct);
                Match(roleId, r.RoleId);
                await s.DeleteRoleAsync(Token(c), roleId, r.ExpectedVersion, ct);
                return Results.NoContent();
            }).WithMetadata(new AdministrationEndpointAccess("roles"));
        endpoints.MapGet(root + "/role-assignments/{userId:guid}",
            async (HttpContext c, Guid userId, AdministrationChannelService s, CancellationToken ct) =>
            {
                var target = await s.GetRoleAssignmentTargetAsync(Token(c), userId, ct);
                return Results.Ok(new AdministrationUserDto(target.Id, target.DisplayName, target.RoleIds,
                    (ChannelPermission)target.Permissions, target.IsCreator));
            }).WithMetadata(new AdministrationEndpointAccess("roles"));
        endpoints.MapPost(root + "/role-assignments",
            async (HttpContext c, AdministrationChannelService s, CancellationToken ct) =>
            {
                var r = await ReadAsync<SetRoleAssignmentRequest>(c, x => x.RequestId, ct);
                await s.SetAssignmentAsync(Token(c), r.UserId, r.RoleId, r.Assigned, ct);
                return Results.NoContent();
            }).WithMetadata(new AdministrationEndpointAccess("roles"));
        endpoints.MapPost(root + "/channels",
            async (HttpContext c, AdministrationChannelService s, CancellationToken ct) =>
            {
                var r = await ReadAsync<CreateChannelRequest>(c, x => x.RequestId, ct);
                var rules = ChannelContractMapper.InitialAccess(r);
                return Results.Ok(new ChannelMutationResult(
                    ChannelContractMapper.ToManagedContract(await s.CreateChannelAsync(Token(c), r.RequestId, r.Name,
                        Kind(r.Type), r.ParentId, r.Position, r.IconKey, ct, rules, ChannelContractMapper.InitialVoice(r)))));
            }).WithMetadata(new AdministrationEndpointAccess("channels"));

        endpoints.MapPost(root + "/channels/announcement",
            async (HttpContext c, AdministrationChannelService s, CancellationToken ct) =>
            {
                var r = await ReadAsync<CreateChannelRequest>(c, x => x.RequestId, ct);
                if (r.Type != ChannelType.Text)
                    throw new TextChannelException(ApiErrorCodes.ChannelTypeInvalid,
                        "An announcement channel must be a text channel.");
                var rules = ChannelContractMapper.InitialAccess(r);
                return Results.Ok(new ChannelMutationResult(ChannelContractMapper.ToManagedContract(
                    await s.CreateAnnouncementChannelAsync(Token(c), r.RequestId, r.Name, r.ParentId, r.Position,
                        r.IconKey, ct, rules, ChannelContractMapper.InitialVoice(r)))));
            }).WithMetadata(new AdministrationEndpointAccess("channels", DomainPermission.ManageServerSettings));

        endpoints.MapPut(root + "/channels/{channelId:guid}",
            async (HttpContext c, Guid channelId, AdministrationChannelService s, CancellationToken ct) =>
            {
                var r = await ReadAsync<UpdateChannelRequest>(c, x => x.RequestId, ct);
                Match(channelId, r.ChannelId);
                var result = await s.UpdateChannelAsync(Token(c), channelId,
                    r.Name, r.ParentId, r.Position, r.ExpectedVersion, r.Icon is not null, r.Icon?.IconKey, ct,
                    ChannelContractMapper.VoiceUpdate(r), ChannelContractMapper.OverwriteUpdates(r));
                return Results.Ok(ChannelContractMapper.UpdateResult(result));
            }).WithMetadata(new AdministrationEndpointAccess("channels"));
        endpoints.MapPost(root + "/channels/{channelId:guid}/archive",
            async (HttpContext c, Guid channelId, AdministrationChannelService s, CancellationToken ct) =>
            {
                var r = await ReadAsync<ArchiveChannelRequest>(c, x => x.RequestId, ct);
                Match(channelId, r.ChannelId);
                return Results.Ok(new ChannelMutationResult(
                    ChannelContractMapper.ToManagedContract(await s.SetArchivedAsync(Token(c), channelId,
                        r.ExpectedVersion, true, ct))));
            }).WithMetadata(new AdministrationEndpointAccess("channels"));
        endpoints.MapPost(root + "/channels/{channelId:guid}/restore",
            async (HttpContext c, Guid channelId, AdministrationChannelService s, CancellationToken ct) =>
            {
                var r = await ReadAsync<RestoreChannelRequest>(c, x => x.RequestId, ct);
                Match(channelId, r.ChannelId);
                return Results.Ok(new ChannelMutationResult(
                    ChannelContractMapper.ToManagedContract(await s.SetArchivedAsync(Token(c), channelId,
                        r.ExpectedVersion, false, ct))));
            }).WithMetadata(new AdministrationEndpointAccess("channels"));
        endpoints.MapPut(root + "/channels/{channelId:guid}/overwrites/{roleId:guid}",
            async (HttpContext c, Guid channelId, Guid roleId, AdministrationChannelService s, CancellationToken ct) =>
            {
                var r = await ReadAsync<UpsertChannelRoleOverwriteRequest>(c, x => x.RequestId, ct);
                Match(channelId, r.ChannelId);
                Match(roleId, r.RoleId);
                return Results.Ok(Overwrite(await s.SetOverwriteAsync(Token(c), channelId, roleId,
                    (DomainPermission)r.Allow, (DomainPermission)r.Deny, r.ExpectedVersion, ct)));
            }).WithMetadata(new AdministrationEndpointAccess("channelAccess"));
        endpoints.MapDelete(root + "/channels/{channelId:guid}/overwrites/{roleId:guid}",
            async (HttpContext c, Guid channelId, Guid roleId, AdministrationChannelService s, CancellationToken ct) =>
            {
                var r = await ReadAsync<DeleteChannelRoleOverwriteRequest>(c, x => x.RequestId, ct);
                Match(channelId, r.ChannelId);
                Match(roleId, r.RoleId);
                await s.DeleteOverwriteAsync(Token(c), channelId, roleId, r.ExpectedVersion, ct);
                return Results.NoContent();
            }).WithMetadata(new AdministrationEndpointAccess("channelAccess"));
        return endpoints;
    }

    private static string Token(HttpContext c)
    {
        return AccessCredentials.BearerToken(c.Request)
               ?? throw new ConnectionSecurityException(
                   "Administrator authentication is required.",
                   ApiErrorCodes.Forbidden);
    }

    private static async Task<T> ReadAsync<T>(HttpContext c, Func<T, Guid> requestId, CancellationToken ct)
        where T : class
    {
        var request = await c.Request.ReadFromJsonAsync<T>(ct) ?? throw new ArgumentException("A request is required.");
        ApiRequestReader.RequireRequestId(c, requestId(request));
        return request;
    }

    private static void Match(Guid route, Guid body)
    {
        if (route != body) throw new ArgumentException("The request identity is invalid.");
    }

    private static ChannelRoleOverwriteDto Overwrite(ChannelOverwriteRecord x)
    {
        return new ChannelRoleOverwriteDto(x.ChannelId, x.RoleId,
            (ChannelPermission)x.Allow, (ChannelPermission)x.Deny, x.Version);
    }

    private static TextChannelKind Kind(ChannelType type)
    {
        return ChannelContractMapper.CreatableKind(type) ?? throw new ArgumentException("The channel type is invalid.");
    }
}
