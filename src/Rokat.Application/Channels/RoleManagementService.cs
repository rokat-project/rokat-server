namespace Rokat.Application.Channels;

/// <summary>Reads role definitions after checking the ManageRoles permission.</summary>
public sealed class RoleManagementService(ChannelAuthorizationService authorization, IRoleDefinitionStore store)
{
    public async Task<IReadOnlyList<RoleRecord>> GetAllAsync(Guid actorId,
        CancellationToken cancellationToken = default)
    {
        await authorization.RequireServerAsync(actorId, ChannelPermission.ManageRoles, cancellationToken);
        return await store.GetAllAsync(cancellationToken);
    }
}
