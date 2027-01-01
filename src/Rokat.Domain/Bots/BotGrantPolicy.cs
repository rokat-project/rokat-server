using Rokat.Domain.Channels;

namespace Rokat.Domain.Bots;

/// <summary>Defines independent installation permissions and maps them to shared operation capabilities.</summary>
public static class BotGrantPolicy
{
    public static IReadOnlyList<string> All { get; } = Array.AsReadOnly([
        "messages.read", "messages.send", "messages.moderate", "reactions.write", "mentions.send",
        "files.read", "files.write", "polls.create", "polls.manage", "pins.manage", "members.read",
        "roles.assign", "members.timeout", "members.kick", "members.ban", "voice.moderate",
        "channels.create", "channels.edit", "channels.delete", "channels.permissions",
        "voice.connect", "voice.audio.send", "voice.read"
    ]);

    private static readonly HashSet<string> Supported = [with(StringComparer.Ordinal), .. All];

    public static void RequireDeclaration(IReadOnlyCollection<string>? required, IReadOnlyCollection<string>? optional) =>
        ReadDeclaration(required, optional);

    public static ChannelPermission Approve(IReadOnlyCollection<string>? required,
        IReadOnlyCollection<string>? optional,
        IReadOnlyCollection<string>? requested)
    {
        var (necessary, declared) = ReadDeclaration(required, optional);
        declared.UnionWith(necessary);
        var approved = Read(requested, "BotGrantInvalid");
        if (!necessary.IsSubsetOf(approved) || !approved.IsSubsetOf(declared)) throw Invalid("BotGrantInvalid");
        return Capabilities(approved);
    }

    public static ChannelPermission Capabilities(IReadOnlyCollection<string> permissions)
    {
        return permissions.Aggregate(ChannelPermission.ViewChannel,
            static (result, permission) => result | permission switch
            {
                "messages.read" => ChannelPermission.ReadForumHistory,
                "messages.send" => ChannelPermission.SendMessages | ChannelPermission.SendForumReplies |
                                   ChannelPermission.UseMarkdown | ChannelPermission.ReadForumHistory,
                "messages.moderate" => ChannelPermission.ManageMessages,
                "reactions.write" => ChannelPermission.AddReactions,
                "files.read" => ChannelPermission.UseFileStorage,
                "files.write" => ChannelPermission.UseFileStorage | ChannelPermission.AttachFiles |
                                 ChannelPermission.SendVoiceMessages,
                "polls.create" => ChannelPermission.CreatePolls | ChannelPermission.SendMessages |
                                  ChannelPermission.SendForumReplies | ChannelPermission.ReadForumHistory,
                "polls.manage" => ChannelPermission.ManagePolls,
                "pins.manage" => ChannelPermission.ManagePinnedMessages,
                "roles.assign" => ChannelPermission.ManageRoles,
                "members.timeout" => ChannelPermission.ModerateMembers,
                "members.kick" => ChannelPermission.KickMembers,
                "members.ban" => ChannelPermission.BanMembers,
                "voice.moderate" => ChannelPermission.ModerateVoice | ChannelPermission.MuteMembers |
                                    ChannelPermission.MoveMembers,
                "channels.create" => ChannelPermission.ManageChannels,
                "channels.edit" or "channels.permissions" => ChannelPermission.ManageChannel,
                "channels.delete" => ChannelPermission.ManageChannel | ChannelPermission.ReadForumHistory,
                "voice.connect" => ChannelPermission.Connect,
                "voice.audio.send" => ChannelPermission.Speak,
                _ => ChannelPermission.None
            });
    }

    public static void RequirePermissionCap(long cap)
    {
        if ((cap & ~(long)Capabilities(All)) != 0) throw Invalid("BotGrantInvalid");
    }

    private static (HashSet<string> Required, HashSet<string> Optional) ReadDeclaration(
        IReadOnlyCollection<string>? required, IReadOnlyCollection<string>? optional)
    {
        const string error = "BotConfigurationInvalid";
        var necessary = Read(required, error);
        var additional = Read(optional, error);
        return necessary.Overlaps(additional) ? throw Invalid(error) : (necessary, additional);
    }

    private static HashSet<string> Read(IReadOnlyCollection<string?>? permissions, string error)
    {
        if (permissions is null || permissions.Count > Supported.Count) throw Invalid(error);
        var result = new HashSet<string>(StringComparer.Ordinal);
        return permissions.All(permission => permission is not null && Supported.Contains(permission) && result.Add(permission))
            ? result
            : throw Invalid(error);
    }

    private static BotRuleException Invalid(string code)
    {
        return new BotRuleException(code, "The bot permissions are unsupported or outside the approved declaration.");
    }
}
