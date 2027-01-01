namespace Rokat.Domain.Channels;

/// <summary>Provides stable identities and the default permissions for a new server.</summary>
public static class ChannelDefaults
{
    public static readonly Guid EveryoneRoleId = new("00000000-0000-0000-0000-000000000001");
    public static readonly Guid CreatorRoleId = new("00000000-0000-0000-0000-000000000003");
    public const string CreatorRoleName = "Создатель";

    public static readonly ChannelPermission CreatorPermissions = Enum.GetValues<ChannelPermission>()
        .Aggregate(ChannelPermission.None, (permissions, next) => permissions | next);

    public static readonly Guid GeneralChannelId = new("00000000-0000-0000-0000-000000000002");
    public const string EveryoneRoleName = "Everyone";

    public const ChannelPermission ChannelBasePermissions =
        ChannelPermission.Connect | ChannelPermission.Speak | ChannelPermission.SendMessages |
        ChannelPermission.CreateForumPosts | ChannelPermission.SendForumReplies | ChannelPermission.ReadForumHistory;

    public const ChannelPermission EveryonePermissions =
        ChannelPermission.ViewChannel | ChannelBasePermissions
                                      | ChannelPermission.StartStreams
                                      | ChannelPermission.AttachFiles | ChannelPermission.UseFileStorage |
                                      ChannelPermission.AddReactions
                                      | ChannelPermission.CreatePolls | ChannelPermission.UseMarkdown |
                                      ChannelPermission.CreateTemporaryRooms;
}
