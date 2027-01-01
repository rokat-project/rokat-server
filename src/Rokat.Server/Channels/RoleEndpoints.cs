using Rokat.Application.Channels;
using Rokat.Server.Security;
using static Rokat.Server.Channels.ChannelContractMapper;
using static Rokat.Server.Channels.TextChannelEndpoints;

namespace Rokat.Server.Channels;

/// <summary>Maps role definitions and delegated assignment reads and mutations to HTTP.</summary>
public static class RoleEndpoints
{
    public static void MapRoleEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(ProtocolConstants.RoleAssignmentsPath, SetRoleAssignmentAsync);
        endpoints.MapGet(ProtocolConstants.RolesPath, GetRolesAsync);
        endpoints.MapGet("/api/v1/roles/assignable", AssignableRolesAsync);
        endpoints.MapGet("/api/v1/role-assignments/{userId:guid}", RoleAssignmentsAsync);
        endpoints.MapGet("/api/v1/role-assignment-users", RoleAssignmentUsersAsync);
    }

    private static async Task<IResult> SetRoleAssignmentAsync(HttpContext context, RoleAssignmentService service,
        CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<SetRoleAssignmentRequest>(cancellationToken)
                      ?? throw new TextChannelException(ApiErrorCodes.RoleAssignmentInvalid,
                          "The role assignment request is required.");
        if (request.RequestId == Guid.Empty || request.UserId == Guid.Empty || request.RoleId == Guid.Empty)
            throw new TextChannelException(ApiErrorCodes.RoleAssignmentInvalid,
                "The role assignment request is invalid.");
        ApiProblemResults.SetRequestId(context, request.RequestId);
        var actor = UserId(context);
        if (request.Assigned) await service.AssignAsync(actor, request.UserId, request.RoleId, cancellationToken);
        else await service.RemoveAsync(actor, request.UserId, request.RoleId, cancellationToken);
        return Results.Ok(new RoleAssignmentDto(request.UserId, request.RoleId, 1));
    }

    private static async Task<IResult> GetRolesAsync(HttpContext context, RoleManagementService service,
        CancellationToken cancellationToken)
    {
        var roles = await service.GetAllAsync(UserId(context), cancellationToken);
        return Results.Ok(roles.Select(ToContract).ToArray());
    }

    private static async Task<IResult> RoleAssignmentUsersAsync(HttpContext context,
        ChannelManagementReadService service, CancellationToken cancellationToken)
    {
        return Results.Ok((await service.GetUsersAsync(UserId(context), cancellationToken))
            .Select(x => new RoleAssignmentUserDto(x.UserId, x.DisplayName)).ToArray());
    }

    private static async Task<IResult> AssignableRolesAsync(HttpContext context, ChannelManagementReadService service,
        CancellationToken cancellationToken)
    {
        return Results.Ok((await service.GetAssignableRolesAsync(UserId(context), cancellationToken))
            .Select(ToContract).ToArray());
    }

    private static async Task<IResult> RoleAssignmentsAsync(HttpContext context, Guid userId,
        ChannelManagementReadService service, CancellationToken cancellationToken)
    {
        return Results.Ok((await service.GetAssignmentsAsync(UserId(context), userId, cancellationToken))
            .Select(x => new RoleAssignmentDto(x.UserId, x.RoleId, x.Version)).ToArray());
    }
}
