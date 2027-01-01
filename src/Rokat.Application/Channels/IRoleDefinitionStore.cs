namespace Rokat.Application.Channels;

/// <summary>Persistence boundary for server role definitions.</summary>
public interface IRoleDefinitionStore
{
    Task<IReadOnlyList<RoleRecord>> GetAllAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RoleRecord>> GetChannelRolesAsync(CancellationToken cancellationToken = default);

    Task<RoleRecord> CreateAsync(Guid actorId, string name, ChannelPermission permissions, int position = 0,
        string? color = null, Guid? administrationSessionId = null,
        CancellationToken cancellationToken = default);

    Task<RoleRecord> UpdateAsync(Guid actorId, Guid roleId, string name, ChannelPermission permissions,
        long expectedVersion, int position = 0,
        string? color = null, Guid? administrationSessionId = null,
        CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid actorId, Guid roleId, long expectedVersion,
        Guid? administrationSessionId = null, CancellationToken cancellationToken = default);
}
