namespace Rokat.Domain.Channels;

/// <summary>Decides protection of the creator, administrative members and privileged role changes from loaded facts.</summary>
public static class AdministrationPolicy
{
    public static bool CanAct(bool actorIsCreator, ChannelPermission actorPermissions,
        bool targetIsCreator, ChannelPermission targetPermissions, bool sameProfile, bool content)
    {
        if (targetIsCreator) return content;
        if (content && sameProfile) return true;
        return !targetPermissions.HasFlag(ChannelPermission.OpenAdminPanel) || actorIsCreator ||
               actorPermissions.HasFlag(ChannelPermission.ActOnAdministration);
    }

    public static bool CanManagePrivilegedRole(bool actorIsCreator, ChannelPermission current,
        ChannelPermission proposed)
    {
        return actorIsCreator ||
               !(current | proposed).HasFlag(ChannelPermission.ActOnAdministration);
    }

    public static bool CanGrantAdministration(bool actorIsCreator, ChannelPermission actorPermissions,
        ChannelPermission rolePermissions)
    {
        return actorIsCreator ||
               !rolePermissions.HasFlag(ChannelPermission.OpenAdminPanel) ||
               actorPermissions.HasFlag(ChannelPermission.ActOnAdministration);
    }

    public static bool IsAssignableRole(Guid roleId)
    {
        return roleId != ChannelDefaults.CreatorRoleId && roleId != ChannelDefaults.EveryoneRoleId;
    }
}
