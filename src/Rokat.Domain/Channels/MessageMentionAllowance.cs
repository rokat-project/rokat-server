namespace Rokat.Domain.Channels;

/// <summary>Restricts notification targets to explicitly allowed profiles, roles and everyone.</summary>
public sealed class MessageMentionAllowance(
    IReadOnlyCollection<Guid>? profiles = null,
    IReadOnlyCollection<Guid>? roles = null,
    bool everyone = false)
{
    private readonly HashSet<Guid> _profiles = Read(profiles);
    private readonly HashSet<Guid> _roles = Read(roles);

    public bool Everyone { get; } = everyone;
    public bool HasTargets => _profiles.Count > 0 || _roles.Count > 0 || Everyone;
    public bool HasMassTargets => _roles.Count > 0 || Everyone;

    public bool AllowsProfile(Guid id)
    {
        return _profiles.Contains(id);
    }

    public bool AllowsRole(Guid id)
    {
        return id == ChannelDefaults.EveryoneRoleId ? Everyone : _roles.Contains(id);
    }

    private static HashSet<Guid> Read(IReadOnlyCollection<Guid>? ids)
    {
        if (ids is null) return [];

        const string invalidTargets = "Mention targets must contain at most 256 unique non-empty identifiers.";
        if (ids.Count > 256) throw new ArgumentException(invalidTargets);

        var targets = new HashSet<Guid>(ids.Count);
        return ids.All(id => id != Guid.Empty && targets.Add(id)) ? targets : throw new ArgumentException(invalidTargets);
    }
}
