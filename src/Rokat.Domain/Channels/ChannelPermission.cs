namespace Rokat.Domain.Channels;

/// <summary>Permission bits used when evaluating access to a channel.</summary>
[Flags]
public enum ChannelPermission : long
{
    None = 0,
    ViewChannel = 1 << 0,
    ManageMessages = 1 << 1,
    ManageChannels = 1 << 2,
    ActOnAdministration = 1 << 3,
    ManageRoles = 1 << 4,
    ModerateVoice = 1 << 5,
    UseFileStorage = 1 << 6,
    ManageFileStorage = 1 << 7,
    CreatePolls = 1 << 8,
    SendVoiceMessages = 1 << 9,
    ManagePolls = 1 << 10,
    ManagePinnedMessages = 1 << 11,
    AttachFiles = 1 << 12,
    KickMembers = 1 << 13,
    BanMembers = 1 << 14,
    AddReactions = 1 << 15,
    StartStreams = 1 << 16,
    MuteMembers = 1 << 17,
    MoveMembers = 1 << 18,
    OpenAdminPanel = 1 << 19,
    ManageServerSettings = 1 << 20,
    ManageServerAppearance = 1 << 21,
    ManageConnectionLinks = 1 << 22,
    ManageMediaSettings = 1 << 23,
    ManageStorageLimits = 1 << 24,
    ManageDataRetention = 1 << 25,
    ViewDiagnostics = 1 << 26,
    ManageChannel = 1 << 27,
    Connect = 1 << 28,
    Speak = 1 << 29,
    SendMessages = 1 << 30,
    UseMarkdown = 1L << 31,
    CreateTemporaryRooms = 1L << 32,
    CreateForumPosts = 1L << 33,
    SendForumReplies = 1L << 34,
    ReadForumHistory = 1L << 35,
    ManageForumPosts = 1L << 36,

    /// <summary>Manages auto moderation rules, journal access, false-positive reviews and history retention.</summary>
    ManageAutoMod = 1L << 37,
    ModerateMembers = 1L << 39,
    ManageIntegrations = 1L << 40,
    RemoveMembers = 1L << 41
}

/// <summary>Names permission combinations that represent one domain-level access requirement.</summary>
public static class ChannelPermissionRequirements
{
    public const ChannelPermission FileStorageManagement =
        ChannelPermission.UseFileStorage | ChannelPermission.ManageFileStorage;
}
