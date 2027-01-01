using Rokat.Domain.Channels;

namespace Rokat.Application.Security;

/// <summary>Builds deterministic server member groups from trusted activity and role assignments.</summary>
public static class MemberDirectoryProjection
{
    public static IReadOnlyList<MemberDirectoryGroup> Build(IReadOnlyList<MemberDirectoryUser> users,
        IReadOnlyList<MemberDirectoryRole> roles, IReadOnlyList<MemberDirectoryAssignment> assignments)
    {
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentNullException.ThrowIfNull(assignments);
        var orderedRoles = roles.OrderBy(role => role.Id == ChannelDefaults.CreatorRoleId ? 0 : 1)
            .ThenBy(role => role.Position).ThenBy(role => role.Id).ToArray();
        var roleRanks = new Dictionary<Guid, int>(orderedRoles.Length);
        for (var rank = 0; rank < orderedRoles.Length; rank++)
            roleRanks.Add(orderedRoles[rank].Id, rank);

        var groups = new List<MemberDirectoryGroup>();
        if (users.Count == 0 && assignments.Count == 0) return groups;

        var implicitAssignments = roleRanks.ContainsKey(ChannelDefaults.EveryoneRoleId)
            ? users.Select(user => new MemberDirectoryAssignment(user.Id, ChannelDefaults.EveryoneRoleId))
            : [];
        var assignedRoles = assignments.Concat(implicitAssignments).GroupBy(assignment => assignment.UserId)
            .ToDictionary(group => group.Key,
                group => group.Select(assignment => roleRanks.GetValueOrDefault(assignment.RoleId, -1))
                    .Where(rank => rank >= 0).Distinct().Order().Select(rank => orderedRoles[rank]).ToArray());

        var cards = users.Select(user => new MemberDirectoryCard(user.Id, user.DisplayName,
                user.Presence is PresenceStatus.Online or PresenceStatus.Away or PresenceStatus.DoNotDisturb,
                assignedRoles.GetValueOrDefault(user.Id) ?? []))
            .OrderBy(card => card.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(card => card.UserId);

        var onlineRoles = new Dictionary<Guid, List<MemberDirectoryCard>>();
        List<MemberDirectoryCard>? withoutRole = null;
        List<MemberDirectoryCard>? offline = null;
        foreach (var card in cards)
        {
            if (!card.IsOnline)
            {
                (offline ??= []).Add(card);
                continue;
            }

            var role = card.Roles.FirstOrDefault(role => role.Id != ChannelDefaults.EveryoneRoleId);
            if (role is null)
            {
                (withoutRole ??= []).Add(card);
                continue;
            }

            if (!onlineRoles.TryGetValue(role.Id, out var members))
                onlineRoles.Add(role.Id, members = []);
            members.Add(card);
        }

        foreach (var role in orderedRoles)
            if (onlineRoles.TryGetValue(role.Id, out var members))
                groups.Add(new MemberDirectoryGroup(role.Id, role.Name, groups.Count, (MemberDirectoryCard[])[.. members]));

        if (withoutRole is not null)
            groups.Add(new MemberDirectoryGroup(null, null, groups.Count, (MemberDirectoryCard[])[.. withoutRole]));
        if (offline is not null)
            groups.Add(new MemberDirectoryGroup(null, null, groups.Count, (MemberDirectoryCard[])[.. offline]));
        return groups;
    }
}
