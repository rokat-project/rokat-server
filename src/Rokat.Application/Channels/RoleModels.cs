namespace Rokat.Application.Channels;

public sealed record RoleRecord(
    Guid Id,
    string Name,
    ChannelPermission Permissions,
    long Version,
    int Position,
    string? Color = null);
