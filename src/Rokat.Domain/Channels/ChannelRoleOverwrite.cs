namespace Rokat.Domain.Channels;

/// <summary>Stores Allow and Deny channel permissions for one role.</summary>
public sealed class ChannelRoleOverwrite
{
    private ChannelRoleOverwrite()
    {
    }

    public ChannelRoleOverwrite(Guid channelId, Guid roleId, ChannelPermission allowMask, ChannelPermission denyMask)
    {
        if (channelId == Guid.Empty || roleId == Guid.Empty)
            throw new ArgumentException("Channel and role identities are required.");
        if (roleId == ChannelDefaults.CreatorRoleId)
            throw new ChannelRuleException(ChannelRuleFailure.Forbidden, "The creator always has full channel access.");
        PermissionEvaluator.ValidateOverwriteMask(allowMask);
        PermissionEvaluator.ValidateOverwriteMask(denyMask);
        AllowMask = allowMask;
        DenyMask = denyMask;
        ChannelId = channelId;
        RoleId = roleId;
    }

    public Guid ChannelId { get; private set; }
    public Guid RoleId { get; private set; }
    public ChannelPermission AllowMask { get; private set; }
    public ChannelPermission DenyMask { get; private set; }
    public long Version { get; private set; } = 1;

    public void Update(ChannelPermission allowMask, ChannelPermission denyMask)
    {
        PermissionEvaluator.ValidateOverwriteMask(allowMask);
        PermissionEvaluator.ValidateOverwriteMask(denyMask);
        AllowMask = allowMask;
        DenyMask = denyMask;
        Version++;
    }
}
