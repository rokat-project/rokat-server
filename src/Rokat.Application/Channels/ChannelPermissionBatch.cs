namespace Rokat.Application.Channels;

/// <summary>Holds fresh permission results shared only within one read or realtime publication.</summary>
public sealed class ChannelPermissionBatch(
    IReadOnlyDictionary<Guid, ChannelPermission> serverPermissions,
    IReadOnlyDictionary<(Guid UserId, Guid ChannelId), EffectiveChannelPermissions> channelPermissions,
    Guid? creatorId = null,
    ChannelPermission? everyoneServerPermissions = null,
    IReadOnlyDictionary<Guid, ChannelPermission>? everyoneChannelPermissions = null)
{
    public Guid? CreatorId { get; } = creatorId;
    public ChannelPermission? EveryoneServerPermissions { get; } = everyoneServerPermissions;

    public ChannelPermission? GetEveryoneChannelPermissions(Guid channelId)
    {
        return everyoneChannelPermissions is not null && everyoneChannelPermissions.TryGetValue(channelId, out var value)
            ? value
            : null;
    }

    public EffectiveChannelPermissions GetEffective(Guid userId, Guid channelId)
    {
        return channelPermissions.TryGetValue((userId, channelId), out var permissions)
            ? permissions
            : new EffectiveChannelPermissions(ChannelPermission.None);
    }

    public ChannelPermission GetServerPermissions(Guid userId)
    {
        return serverPermissions.GetValueOrDefault(userId, ChannelPermission.None);
    }
}
