namespace Rokat.Application.Channels;

/// <summary>Persists ordinary role assignments after checking current role management permission.</summary>
public interface IChannelRoleStore
{
    Task<bool> IsRoleAssignableAsync(Guid actorId, Guid roleId, CancellationToken cancellationToken = default);

    Task AssignAsync(Guid actorId, Guid userId, Guid roleId,
        Guid? administrationSessionId = null, CancellationToken cancellationToken = default);

    Task RemoveAsync(Guid actorId, Guid userId, Guid roleId,
        Guid? administrationSessionId = null, CancellationToken cancellationToken = default);
}
