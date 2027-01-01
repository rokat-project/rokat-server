using Rokat.Domain.Channels;

namespace Rokat.Domain.Bots;

/// <summary>Owns a fixed-destination incoming webhook and independently rotatable public URL token.</summary>
public sealed class IncomingWebhook
{
    private IncomingWebhook()
    {
    }

    public IncomingWebhook(Guid id, Guid profileId, Guid roleId, Guid channelId, string name, string token,
        bool files, bool rich, bool mentions, DateTimeOffset now)
    {
        if (id == Guid.Empty || profileId == Guid.Empty || roleId == Guid.Empty || channelId == Guid.Empty)
            throw new ArgumentException("Webhook identities are required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        Id = id;
        ProfileId = profileId;
        RoleId = roleId;
        ChannelId = channelId;
        Token = token;
        CreatedAt = now.ToUniversalTime();
        Change(name, true, files, rich, mentions, 0);
    }

    public Guid Id { get; private set; }
    public Guid ProfileId { get; private set; }
    public Guid RoleId { get; private set; }
    public Guid ChannelId { get; private set; }
    public string Name { get; private set; } = "";
    public string Token { get; private set; } = "";
    public bool Enabled { get; private set; }
    public bool Deleted { get; private set; }
    public bool AllowFiles { get; private set; }
    public bool AllowRichContent { get; private set; }
    public bool AllowMentions { get; private set; }
    public long Version { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public ChannelPermission PermissionCap => Enabled && !Deleted
        ? ChannelPermission.ViewChannel | ChannelPermission.SendMessages | ChannelPermission.UseMarkdown |
          (AllowFiles ? ChannelPermission.AttachFiles : ChannelPermission.None)
        : ChannelPermission.None;

    public void Change(string name, bool enabled, bool files, bool rich, bool mentions, long expectedVersion)
    {
        RequireVersion(expectedVersion);
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 128)
            throw new BotRuleException("InvalidRequest", "A valid webhook name is required.");
        var nextVersion = checked(Version + 1);
        Name = name.Trim();
        Enabled = enabled;
        AllowFiles = files;
        AllowRichContent = rich;
        AllowMentions = mentions;
        Version = nextVersion;
    }

    public void Rotate(string token, long expectedVersion)
    {
        RequireVersion(expectedVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        var nextVersion = checked(Version + 1);
        Token = token;
        Version = nextVersion;
    }

    public void Delete(long expectedVersion)
    {
        RequireVersion(expectedVersion);
        var nextVersion = checked(Version + 1);
        Enabled = false;
        Deleted = true;
        Version = nextVersion;
    }

    private void RequireVersion(long version)
    {
        if (Deleted || version != Version)
            throw new BotRuleException("Conflict", "The webhook changed or was removed.");
    }
}
