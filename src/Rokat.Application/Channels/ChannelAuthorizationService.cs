namespace Rokat.Application.Channels;

/// <summary>Resolved permissions for one user and channel.</summary>
public sealed record EffectiveChannelPermissions(
    ChannelPermission Permissions,
    ChannelPermission RequiredReadPermissions = ChannelPermission.ViewChannel)
{
    public ChannelPermission CommonDeniedPermissions { get; init; }
    public bool CanRead => Has(RequiredReadPermissions);

    public bool Has(ChannelPermission required)
    {
        return (Permissions & required) == required;
    }
}

/// <summary>Reads roles and channel overwrites and computes current effective permissions.</summary>
public interface IChannelAuthorizationStore
{
    Task<EffectiveChannelPermissions> GetEffectiveAsync(Guid userId, Guid channelId,
        CancellationToken cancellationToken = default);

    /// <summary>Shares fresh roles and overwrites across users and channels for one operation.</summary>
    Task<ChannelPermissionBatch> GetEffectiveBatchAsync(IReadOnlyCollection<Guid> userIds,
        IReadOnlyCollection<Guid> channelIds, CancellationToken cancellationToken = default);

    /// <summary>Reads bootstrap permissions and computes the Everyone baseline in the same snapshot.</summary>
    Task<ChannelPermissionBatch> GetBootstrapPermissionBatchAsync(Guid userId,
        IReadOnlyCollection<Guid> channelIds, CancellationToken cancellationToken = default);

    /// <summary>Shares one authorization read across only the requested user and channel pairs.</summary>
    Task<ChannelPermissionBatch> GetEffectiveBatchAsync(
        IReadOnlyCollection<(Guid UserId, Guid ChannelId)> pairs, CancellationToken cancellationToken = default);

    Task<ChannelPermission> GetServerPermissionsAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<bool> UserExistsAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<bool> IsTemporaryRoomOwnerAsync(Guid userId, Guid channelId,
        CancellationToken cancellationToken = default);

    Task<string?> GetDisplayNameAsync(Guid userId, CancellationToken cancellationToken = default);
}

/// <summary>Applies current server authorization rules to channel operations.</summary>
public sealed class ChannelAuthorizationService(IChannelAuthorizationStore store)
{
    /// <summary>Allows a temporary room's author to change its access without server-wide management rights.</summary>
    public async Task RequireAccessManagementAsync(Guid userId, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        if (await store.IsTemporaryRoomOwnerAsync(userId, channelId, cancellationToken)) return;
        await RequireAsync(userId, channelId, ChannelPermission.ViewChannel | ChannelPermission.ManageChannels,
            cancellationToken);
    }

    public Task<EffectiveChannelPermissions> GetEffectiveAsync(Guid userId, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        if (userId == Guid.Empty || channelId == Guid.Empty)
            throw new TextChannelException("Forbidden", "An authenticated user is required.");
        return store.GetEffectiveAsync(userId, channelId, cancellationToken);
    }

    public async Task RequireAsync(Guid userId, Guid channelId, ChannelPermission required,
        CancellationToken cancellationToken = default)
    {
        var permissions = await GetEffectiveAsync(userId, channelId, cancellationToken);
        Require(permissions.Permissions, required);
    }

    /// <summary>Checks an already resolved channel snapshot without reading its roles and overwrites again.</summary>
    public static void Require(ChannelPermission permissions, ChannelPermission required)
    {
        if ((permissions & required) != required)
            throw new TextChannelException("Forbidden", "The requested channel operation is not permitted.");
    }

    public async Task RequireServerAsync(Guid userId, ChannelPermission required,
        CancellationToken cancellationToken = default)
    {
        var permissions = await store.GetServerPermissionsAsync(userId, cancellationToken);
        if ((permissions & required) != required)
            throw new TextChannelException("Forbidden", "The requested server operation is not permitted.");
    }

    /// <summary>Returns the current server-wide permission mask for file and administration checks.</summary>
    public Task<ChannelPermission>
        GetServerPermissionsAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return store.GetServerPermissionsAsync(userId, cancellationToken);
    }

    public Task<string?> GetDisplayNameAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return store.GetDisplayNameAsync(userId, cancellationToken);
    }
}
