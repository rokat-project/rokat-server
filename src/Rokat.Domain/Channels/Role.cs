namespace Rokat.Domain.Channels;

/// <summary>Stores an ordered named permission set that may be assigned to profiles.</summary>
public sealed class Role
{
    private static readonly System.Buffers.SearchValues<char> HexDigits = System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");
    private Role()
    {
    }

    public Role(Guid id, string name, ChannelPermission permissionMask, int position = 0, string? color = null)
    {
        if (id == Guid.Empty) throw new ArgumentException("Role identity is required.", nameof(id));
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 128) throw new ArgumentOutOfRangeException(nameof(name));
        if ((long)permissionMask < 0) throw new ArgumentOutOfRangeException(nameof(permissionMask));
        if (id == ChannelDefaults.CreatorRoleId && permissionMask != ChannelDefaults.CreatorPermissions)
            throw new ChannelRuleException(ChannelRuleFailure.Forbidden,
                "The creator always has full server permissions.");
        ArgumentOutOfRangeException.ThrowIfNegative(position);

        SetColor(color);
        Id = id;
        Name = name;
        PermissionMask = permissionMask;
        Position = position;
    }

    public Guid Id { get; private set; }
    public Guid? IncomingWebhookId { get; private init; }
    public string Name { get; private set; } = string.Empty;
    public ChannelPermission PermissionMask { get; private set; }
    public string? Color { get; private set; }
    public int Position { get; private set; }
    public long Version { get; private set; } = 1;

    /// <summary>Creates a protected role used only by the fixed author of one incoming webhook.</summary>
    public static Role CreateWebhook(Guid id, string name, ChannelPermission permissions, Guid webhookId)
    {
        return webhookId == Guid.Empty
            ? throw new ArgumentException("A webhook identity is required.", nameof(webhookId))
            : new Role(id, name, permissions) { IncomingWebhookId = webhookId };
    }

    /// <summary>Changes the fixed webhook role only through its owning integration.</summary>
    public void UpdateWebhook(Guid webhookId, ChannelPermission permissions)
    {
        if (IncomingWebhookId != webhookId)
            throw new InvalidOperationException("The role belongs to another webhook.");
        if ((long)permissions < 0) throw new ArgumentOutOfRangeException(nameof(permissions));
        PermissionMask = permissions;
        Version++;
    }

    /// <summary>Changes a role definition as one optimistic-concurrency mutation.</summary>
    public void Update(string name, ChannelPermission permissions, int position = 0, string? color = null)
    {
        RequireOrdinary();
        if (Id == ChannelDefaults.CreatorRoleId &&
            (permissions != PermissionMask || position != Position || color != Color))
            throw new ChannelRuleException(ChannelRuleFailure.Forbidden, "Only the creator role name can be changed.");
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 128) throw new ArgumentOutOfRangeException(nameof(name));
        if ((long)permissions < 0) throw new ArgumentOutOfRangeException(nameof(permissions));
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        SetColor(color);
        Name = name.Trim();
        PermissionMask = permissions;
        Position = position;
        Version++;
    }

    public void RequireDeletion(bool hasAssignments)
    {
        RequireOrdinary();
        if (!AdministrationPolicy.IsAssignableRole(Id))
            throw new ChannelRuleException(ChannelRuleFailure.Forbidden, "System roles cannot be deleted.");
        if (hasAssignments)
            throw new ChannelRuleException(ChannelRuleFailure.Conflict, "The role is assigned to one or more users.");
    }

    private void RequireOrdinary()
    {
        if (IncomingWebhookId.HasValue)
            throw new ChannelRuleException(ChannelRuleFailure.Forbidden,
                "Managed bot roles can only be changed through their integration.");
    }

    private void SetColor(string? color)
    {
        color = string.IsNullOrWhiteSpace(color) ? null : color.Trim().ToUpperInvariant();
        if (color is not null &&
            (color is not { Length: 7 } || !color.StartsWith('#') || color.AsSpan(1).ContainsAnyExcept(HexDigits)))
            throw new ArgumentException("A role color must use #RRGGBB.");
        Color = color;
    }
}
