using Rokat.Application.Channels;
using Rokat.Server.Realtime;
using Rokat.Server.Security;
using static Rokat.Server.Channels.ChannelContractMapper;
using static Rokat.Server.Channels.TextChannelEndpoints;

namespace Rokat.Server.Channels;

/// <summary>Maps channel structure, permissions, settings and participant reads to HTTP.</summary>
public static class ChannelManagementEndpoints
{
    public static void MapChannelManagementEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/channels", CreateChannelAsync);
        endpoints.MapGet("/api/v1/channels/access-roles", async (HttpContext c, ChannelManagementReadService s, CancellationToken ct) =>
            Results.Ok((await s.GetInitialAccessRolesAsync(UserId(c), ct)).Select(ToContract).ToArray()));
        endpoints.MapPost("/api/v1/categories", CreateCategoryAsync);
        endpoints.MapPut("/api/v1/channels/{channelId:guid}", UpdateChannelAsync);
        endpoints.MapDelete("/api/v1/channels/{channelId:guid}", DeleteChannelAsync);
        endpoints.MapPost("/api/v1/channels/{channelId:guid}/archive", ArchiveChannelAsync);
        endpoints.MapPost("/api/v1/channels/{channelId:guid}/restore", RestoreChannelAsync);
        endpoints.MapPut("/api/v1/channels/{channelId:guid}/overwrites/{roleId:guid}", UpsertOverwriteAsync);
        endpoints.MapDelete("/api/v1/channels/{channelId:guid}/overwrites/{roleId:guid}", DeleteOverwriteAsync);
        endpoints.MapGet("/api/v1/channels/{channelId:guid}/permissions", GetPermissionsAsync);
        endpoints.MapGet("/api/v1/channels/{channelId:guid}/settings", ChannelSettingsAsync);
        endpoints.MapGet("/api/v1/channels/{channelId:guid}/participants", ParticipantsAsync);
        endpoints.MapGet("/api/v1/channels/{channelId:guid}/access", ChannelAccessAsync);
    }

    private static async Task<IResult> DeleteChannelAsync(HttpContext context, Guid channelId,
        ChannelDeletionService service, CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<DeleteChannelRequest>(cancellationToken)
                      ?? throw new TextChannelException(ApiErrorCodes.InvalidRequest,
                          "The channel request is required.");
        ApiProblemResults.SetRequestId(context, request.RequestId);
        await service.DeleteAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context),
            channelId, request.RequestId, request.ExpectedVersion, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> CreateChannelAsync(HttpContext context, ChannelManagementService service,
        CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<CreateChannelRequest>(cancellationToken)
                      ?? throw new TextChannelException(ApiErrorCodes.InvalidRequest,
                          "The channel request is required.");
        ApiProblemResults.SetRequestId(context, request.RequestId);
        var type = CreatableKind(request.Type) ??
                   throw new TextChannelException(ApiErrorCodes.ChannelTypeInvalid, "The channel type is invalid.");
        var result = await service.CreateAsync(
            new CreateChannelCommand(request.RequestId, UserId(context), request.Name, type, request.ParentId,
                request.Position, IconKey: request.IconKey, InitialOverwrites: InitialAccess(request),
                InitialVoiceSettings: InitialVoice(request)),
            cancellationToken);
        return Results.Ok(new ChannelMutationResult(ToManagedContract(result)));
    }

    private static async Task<IResult> CreateCategoryAsync(HttpContext context, ChannelManagementService service,
        CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<CreateCategoryRequest>(cancellationToken)
                      ?? throw new TextChannelException(ApiErrorCodes.InvalidRequest,
                          "The category request is required.");
        ApiProblemResults.SetRequestId(context, request.RequestId);
        var result = await service.CreateAsync(
            new CreateChannelCommand(request.RequestId, UserId(context), request.Name, TextChannelKind.Category,
                null, request.Position), cancellationToken);
        return Results.Ok(new ChannelMutationResult(ToManagedContract(result)));
    }

    private static async Task<IResult> UpdateChannelAsync(HttpContext context, Guid channelId,
        ChannelManagementService service, CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<UpdateChannelRequest>(cancellationToken)
                      ?? throw new TextChannelException(ApiErrorCodes.InvalidRequest,
                          "The channel request is required.");
        if (request.RequestId == Guid.Empty || request.ChannelId != channelId)
            throw new TextChannelException(ApiErrorCodes.InvalidRequest, "The channel identity is invalid.");
        ApiProblemResults.SetRequestId(context, request.RequestId);
        var result = await service.UpdateAsync(
            new UpdateChannelCommand(UserId(context), channelId, request.Name, request.ParentId, request.Position,
                request.ExpectedVersion, IconSpecified: request.Icon is not null, IconKey: request.Icon?.IconKey,
                VoiceSettings: VoiceUpdate(request), OverwriteChanges: OverwriteUpdates(request),
                Profile: Rokat.Server.Security.RokatAccessAuthenticationHandler.RequirePrincipal(context)),
            cancellationToken);
        return Results.Ok(UpdateResult(result));
    }

    private static Task<IResult> ArchiveChannelAsync(HttpContext context, Guid channelId,
        ChannelManagementService service, CancellationToken cancellationToken)
    {
        return SetArchiveAsync(context, channelId, service, true, cancellationToken);
    }

    private static Task<IResult> RestoreChannelAsync(HttpContext context, Guid channelId,
        ChannelManagementService service, CancellationToken cancellationToken)
    {
        return SetArchiveAsync(context, channelId, service, false, cancellationToken);
    }

    private static async Task<IResult> UpsertOverwriteAsync(HttpContext context, Guid channelId, Guid roleId,
        ChannelOverwriteService service, CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<UpsertChannelRoleOverwriteRequest>(cancellationToken)
                      ?? throw new TextChannelException(ApiErrorCodes.OverwriteInvalid,
                          "The overwrite request is required.");
        if (request.RequestId == Guid.Empty || request.ChannelId != channelId || request.RoleId != roleId)
            throw new TextChannelException(ApiErrorCodes.OverwriteInvalid, "The overwrite request is invalid.");
        ApiProblemResults.SetRequestId(context, request.RequestId);
        var result = await service.UpsertAsync(UserId(context), channelId, roleId,
            (Rokat.Domain.Channels.ChannelPermission)(long)request.Allow,
            (Rokat.Domain.Channels.ChannelPermission)(long)request.Deny, request.ExpectedVersion,
            cancellationToken);
        return Results.Ok(new ChannelRoleOverwriteDto(result.ChannelId, result.RoleId,
            (ChannelPermission)(long)result.Allow,
            (ChannelPermission)(long)result.Deny, result.Version));
    }

    private static async Task<IResult> DeleteOverwriteAsync(HttpContext context, Guid channelId, Guid roleId,
        ChannelOverwriteService service, CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<DeleteChannelRoleOverwriteRequest>(cancellationToken)
                      ?? throw new TextChannelException(ApiErrorCodes.OverwriteInvalid,
                          "The overwrite request is required.");
        if (request.RequestId == Guid.Empty || request.ChannelId != channelId || request.RoleId != roleId)
            throw new TextChannelException(ApiErrorCodes.OverwriteInvalid, "The overwrite request is invalid.");
        ApiProblemResults.SetRequestId(context, request.RequestId);
        await service.DeleteAsync(UserId(context), channelId, roleId, request.ExpectedVersion, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> GetPermissionsAsync(HttpContext context, Guid channelId,
        TextChannelService channels, CancellationToken cancellationToken)
    {
        var userId = UserId(context);
        if (channelId == Guid.Empty)
            throw new TextChannelException(ApiErrorCodes.Forbidden, "An authenticated user is required.");
        var channel = await channels.GetChannelAsync(userId, channelId, cancellationToken);
        // Topic permissions are exposed through forum reads, just as in the channel-list projection.
        if (channel is null || channel.Type == TextChannelKind.ForumPost)
            throw new TextChannelException(ApiErrorCodes.ChannelNotFound, "The channel was not found.");
        return Results.Ok(new PermissionSnapshot(channelId,
            (ChannelPermission)(long)channel.Permissions, channel.Version));
    }

    private static async Task<IResult> SetArchiveAsync(HttpContext context, Guid channelId,
        ChannelManagementService service, bool archived, CancellationToken cancellationToken)
    {
        Guid requestId;
        long expected;
        if (archived)
        {
            var request = await context.Request.ReadFromJsonAsync<ArchiveChannelRequest>(cancellationToken)
                          ?? throw new TextChannelException(ApiErrorCodes.InvalidRequest,
                              "The archive request is required.");
            requestId = request.RequestId;
            expected = request.ExpectedVersion;
        }
        else
        {
            var request = await context.Request.ReadFromJsonAsync<RestoreChannelRequest>(cancellationToken)
                          ?? throw new TextChannelException(ApiErrorCodes.InvalidRequest,
                              "The restore request is required.");
            requestId = request.RequestId;
            expected = request.ExpectedVersion;
        }

        if (requestId == Guid.Empty)
            throw new TextChannelException(ApiErrorCodes.InvalidRequest, "The request id is required.");
        ApiProblemResults.SetRequestId(context, requestId);
        var result =
            await service.SetArchivedAsync(UserId(context), channelId, expected, archived, cancellationToken);
        return Results.Ok(new ChannelMutationResult(ToManagedContract(result)));
    }

    private static async Task<IResult> ChannelSettingsAsync(HttpContext context, Guid channelId,
        ChannelSettingsService service, CancellationToken cancellationToken)
    {
        return Results.Ok(await service.ReadAsync(UserId(context), channelId, cancellationToken));
    }

    private static async Task<IResult> ParticipantsAsync(HttpContext context, Guid channelId,
        ChannelPresenceService presence, CancellationToken cancellationToken)
    {
        return Results.Ok(await presence.GetAsync(UserId(context), channelId, cancellationToken));
    }

    private static async Task<IResult> ChannelAccessAsync(HttpContext context, Guid channelId,
        ChannelManagementReadService service, CancellationToken cancellationToken)
    {
        var (roles, overwrites) = await service.GetAccessAsync(UserId(context), channelId, cancellationToken);
        return Results.Ok(new ChannelAccessResponse(channelId,
            (RoleDto[])[.. roles.Select(ToContract)],
            (ChannelRoleOverwriteDto[])[.. overwrites.Select(x => new ChannelRoleOverwriteDto(x.ChannelId, x.RoleId, (ChannelPermission)x.Allow,
                (ChannelPermission)x.Deny, x.Version))]));
    }
}
