namespace Rokat.Application.Channels;

public sealed record ChannelOverwriteRecord(
    Guid ChannelId,
    Guid RoleId,
    ChannelPermission Allow,
    ChannelPermission Deny,
    long Version);
