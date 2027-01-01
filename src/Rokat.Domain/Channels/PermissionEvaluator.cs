namespace Rokat.Domain.Channels;

/// <summary>Calculates effective channel permissions using role and overwrite masks.</summary>
public static class PermissionEvaluator
{
    private const ChannelPermission ServerPermissions = ChannelPermission.ManageChannels |
                                                        ChannelPermission.ManageRoles
                                                        | ChannelPermission.ManageFileStorage
                                                        | ChannelPermission.UseFileStorage
                                                        | ChannelPermission.KickMembers | ChannelPermission.BanMembers
                                                        | ChannelPermission.RemoveMembers
                                                        | ChannelPermission.OpenAdminPanel
                                                        | ChannelPermission.ActOnAdministration
                                                        | ChannelPermission.ManageServerSettings
                                                        | ChannelPermission.ManageServerAppearance
                                                        | ChannelPermission.ManageConnectionLinks
                                                        | ChannelPermission.ManageMediaSettings
                                                        | ChannelPermission.ManageStorageLimits
                                                        | ChannelPermission.ManageDataRetention
                                                        | ChannelPermission.ViewDiagnostics
                                                        | ChannelPermission.CreateTemporaryRooms
                                                        | ChannelPermission.ManageAutoMod
                                                        | ChannelPermission.ModerateMembers;

    public static ChannelPermission Evaluate(ChannelPermission basePermissions,
        ChannelPermission allow, ChannelPermission deny)
    {
        return (basePermissions | (allow & ~ServerPermissions)) & ~(deny & ~ServerPermissions);
    }

    public static ChannelPermission EvaluateServer(IReadOnlyCollection<ChannelPermission> rolePermissions,
        bool isCreator)
    {
        return isCreator
            ? ChannelDefaults.CreatorPermissions
            : rolePermissions.Count == 0
                ? ChannelDefaults.EveryonePermissions
                : rolePermissions.Aggregate(ChannelDefaults.ChannelBasePermissions, (all, next) => all | next);
    }

    public static ChannelPermission RestrictAfk(bool isAfk, ChannelPermission permissions)
    {
        return isAfk
            ? permissions & (ChannelPermission.ViewChannel | ChannelPermission.Connect | ChannelPermission.MoveMembers)
            : permissions;
    }

    public static ChannelPermission GrantTemporaryOwner(bool isOwner, ChannelPermission permissions)
    {
        return isOwner ? permissions | ChannelPermission.ViewChannel | ChannelPermission.ManageChannel : permissions;
    }

    public static void ValidateOverwriteMask(ChannelPermission mask)
    {
        if ((mask & ServerPermissions) != 0)
            throw new ArgumentException("Server permissions cannot be overridden by a channel.", nameof(mask));
    }
}
