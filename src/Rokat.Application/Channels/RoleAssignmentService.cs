namespace Rokat.Application.Channels;

/// <summary>Validates ordinary role assignments for profiles with role management permission.</summary>
public sealed class RoleAssignmentService(IChannelRoleStore store)
{
    public Task AssignAsync(Guid actorId, Guid targetUserId, Guid roleId,
        CancellationToken cancellationToken = default) =>
        SetAssignmentAsync(actorId, targetUserId, roleId, assigned: true, cancellationToken);

    public Task RemoveAsync(Guid actorId, Guid targetUserId, Guid roleId,
        CancellationToken cancellationToken = default) =>
        SetAssignmentAsync(actorId, targetUserId, roleId, assigned: false, cancellationToken);

    private async Task SetAssignmentAsync(Guid actorId, Guid targetUserId, Guid roleId, bool assigned,
        CancellationToken cancellationToken)
    {
        if (targetUserId == Guid.Empty || roleId == Guid.Empty)
            throw new TextChannelException("RoleAssignmentInvalid", "The user and role are required.");
        if (!await store.IsRoleAssignableAsync(actorId, roleId, cancellationToken))
            throw new TextChannelException("Forbidden", "Role management permission is required.");

        if (assigned) await store.AssignAsync(actorId, targetUserId, roleId, cancellationToken: cancellationToken);
        else await store.RemoveAsync(actorId, targetUserId, roleId, cancellationToken: cancellationToken);
    }
}
