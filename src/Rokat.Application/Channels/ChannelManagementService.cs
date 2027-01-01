namespace Rokat.Application.Channels;

/// <summary>Checks ManageChannels before changing channels and categories.</summary>
public sealed class ChannelManagementService(ChannelAuthorizationService authorization, IChannelManagementStore store)
{
    public async Task<TextChannelRecord> CreateAsync(CreateChannelCommand command,
        CancellationToken cancellationToken = default)
    {
        await authorization.RequireServerAsync(command.ActorId, ChannelPermission.ManageChannels, cancellationToken);
        if (command is { Type: TextChannelKind.Category, ParentId: not null })
            throw new TextChannelException("Conflict", "Categories must be at the root.");
        return await store.CreateAsync(command, cancellationToken);
    }

    public async Task<TextChannelRecord> UpdateAsync(UpdateChannelCommand command,
        CancellationToken cancellationToken = default)
    {
        if (command.OverwriteChanges is { Count: > 0 })
            await authorization.RequireAccessManagementAsync(command.ActorId, command.ChannelId, cancellationToken);
        else
            await RequireManagementAsync(command.ActorId, command.ChannelId, cancellationToken);
        return await store.UpdateAsync(command, cancellationToken);
    }

    public async Task<TextChannelRecord> SetArchivedAsync(Guid actorId, Guid channelId, long expectedVersion,
        bool archived, CancellationToken cancellationToken = default)
    {
        await RequireManagementAsync(actorId, channelId, cancellationToken);
        return await store.SetArchivedAsync(actorId, channelId, expectedVersion, archived, cancellationToken: cancellationToken);
    }

    private async Task RequireManagementAsync(Guid actorId, Guid channelId, CancellationToken cancellationToken)
    {
        var permissions = await authorization.GetEffectiveAsync(actorId, channelId, cancellationToken);
        if (!permissions.Has(ChannelPermission.ManageChannels) && !permissions.Has(ChannelPermission.ManageChannel))
            throw new TextChannelException("Forbidden", "Channel management permission is required.");
    }
}
