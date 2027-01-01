namespace Rokat.Application.Security;

public sealed record MemberDirectoryUser(
    Guid Id,
    string DisplayName,
    PresenceStatus Presence);

public sealed record MemberDirectoryRole(Guid Id, string Name, int Position, string? Color = null);

public sealed record MemberDirectoryAssignment(Guid UserId, Guid RoleId);

public sealed record MemberDirectoryCard(
    Guid UserId,
    string DisplayName,
    bool IsOnline,
    IReadOnlyList<MemberDirectoryRole> Roles);

public sealed record MemberDirectoryGroup(
    Guid? RoleId,
    string? RoleName,
    int Position,
    IReadOnlyList<MemberDirectoryCard> Members);
