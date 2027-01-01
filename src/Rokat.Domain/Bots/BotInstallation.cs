using System.Text.Json;

namespace Rokat.Domain.Bots;

public enum BotInstallationState
{
    Active,
    Disabled,
    Deleted
}

public enum BotManifestChange
{
    Unchanged,
    PendingApproval,
    Applied,
    GrantChanged
}

/// <summary>Owns one external bot's consent boundary, local command identity and authorization generation.</summary>
public sealed class BotInstallation
{
    private BotInstallation()
    {
    }

    public BotInstallation(Guid id, Guid botProfileId, string installationUrl, string applicationOrigin,
        Guid applicationId, string manifestJson, string manifestHash, string permissionsJson, string channelsJson,
        long permissionCap, string commandNamespace, Guid installedBy, DateTimeOffset installedAt,
        string manageableRoleIdsJson = "[]")
    {
        if (id == Guid.Empty || botProfileId == Guid.Empty || applicationId == Guid.Empty ||
            installedBy == Guid.Empty)
            throw new ArgumentException("Bot installation identities are required.");
        BotInstallationRules.RequireNamespace(commandNamespace);
        BotGrantPolicy.RequirePermissionCap(permissionCap);
        Id = id;
        BotProfileId = botProfileId;
        InstallationUrl = installationUrl;
        ApplicationOrigin = applicationOrigin;
        ApplicationId = applicationId;
        ManifestJson = manifestJson;
        ManifestHash = manifestHash;
        PermissionsJson = permissionsJson;
        ManageableRoleIdsJson = manageableRoleIdsJson;
        ChannelsJson = channelsJson;
        PermissionCap = permissionCap;
        CommandNamespace = commandNamespace;
        NamespaceKey = commandNamespace;
        InstalledBy = installedBy;
        InstalledAt = installedAt;
        State = BotInstallationState.Active;
    }

    public Guid Id { get; private set; }
    public Guid BotProfileId { get; private set; }
    public string InstallationUrl { get; private set; } = "";
    public string ApplicationOrigin { get; private set; } = "";
    public Guid ApplicationId { get; private set; }
    public string ManifestJson { get; private set; } = "";
    public string ManifestHash { get; private set; } = "";
    public string PermissionsJson { get; private set; } = "[]";
    public string ChannelsJson { get; private set; } = "[]";
    public string ManageableRoleIdsJson { get; private set; } = "[]";
    public long PermissionCap { get; private set; }
    public string CommandNamespace { get; private set; } = "";
    public string? NamespaceKey { get; private set; }
    public BotInstallationState State { get; private set; }
    public long AuthorizationGeneration { get; private set; } = 1;
    public long Version { get; private set; } = 1;
    public Guid InstalledBy { get; private set; }
    public DateTimeOffset InstalledAt { get; private set; }
    public DateTimeOffset? LastActivityAt { get; private set; }
    public string? ProposedManifestJson { get; private set; }
    public string? ProposedManifestHash { get; private set; }

    public void RequireActive()
    {
        if (State != BotInstallationState.Active)
            throw new BotRuleException("BotInstallationDisabled", "The installation is disabled.");
    }

    public void RequireVersion(long expectedVersion)
    {
        if (Version != expectedVersion) throw new BotRuleException("Conflict", "The installation changed.");
    }

    public void RenameNamespace(string value)
    {
        RequireNotDeleted();
        BotInstallationRules.RequireNamespace(value);
        var nextVersion = checked(Version + 1);
        CommandNamespace = value;
        NamespaceKey = value;
        Version = nextVersion;
    }

    /// <summary>Applies an administrator's decision, invalidating authorization only for a different grant.</summary>
    public BotManifestChange UpdateGrant(string manifestJson, string manifestHash, string permissionsJson, string channelsJson,
        long permissionCap, string manageableRoleIdsJson = "[]")
    {
        RequireNotDeleted();
        BotGrantPolicy.RequirePermissionCap(permissionCap);
        if (permissionCap == PermissionCap && SameSet<string>(PermissionsJson, permissionsJson) &&
            SameSet<Guid>(ChannelsJson, channelsJson) && SameSet<Guid>(ManageableRoleIdsJson, manageableRoleIdsJson))
            return ApplyManifest(manifestJson, manifestHash);

        InvalidateAuthorization();
        ReplaceManifest(manifestJson, manifestHash);
        PermissionsJson = permissionsJson;
        ManageableRoleIdsJson = manageableRoleIdsJson;
        ChannelsJson = channelsJson;
        PermissionCap = permissionCap;
        return BotManifestChange.GrantChanged;
    }

    private static bool SameSet<T>(string current, string next) =>
        current == next || (JsonSerializer.Deserialize<HashSet<T>>(current) ?? [])
            .SetEquals(JsonSerializer.Deserialize<T[]>(next) ?? []);

    private BotManifestChange ApplyManifest(string manifestJson, string manifestHash)
    {
        if (ManifestHash == manifestHash && ProposedManifestHash is null) return BotManifestChange.Unchanged;
        Version = checked(Version + 1);
        ReplaceManifest(manifestJson, manifestHash);
        return BotManifestChange.Applied;
    }

    private void ReplaceManifest(string manifestJson, string manifestHash)
    {
        ManifestJson = manifestJson;
        ManifestHash = manifestHash;
        ProposedManifestJson = null;
        ProposedManifestHash = null;
    }

    /// <summary>Includes a newly created channel in this installation's explicit, administrator-editable access list.</summary>
    public void IncludeCreatedChannel(Guid channelId)
    {
        RequireActive();
        if (channelId == Guid.Empty) throw new ArgumentException("A created channel identity is required.");
        var channels = JsonSerializer.Deserialize<Guid[]>(ChannelsJson) ?? [];
        if (channels.Contains(channelId)) return;
        var channelsJson = JsonSerializer.Serialize(channels.Append(channelId).ToArray());
        var nextVersion = checked(Version + 1);
        ChannelsJson = channelsJson;
        Version = nextVersion;
    }

    /// <summary>Retains only existing grants and defers the entire release if a required permission is missing.</summary>
    public BotManifestChange ReceiveManifest(string manifestJson, string manifestHash,
        IReadOnlyCollection<string> required, IReadOnlyCollection<string> optional)
    {
        RequireNotDeleted();
        var granted = JsonSerializer.Deserialize<string[]>(PermissionsJson) ?? [];
        if (required.Except(granted, StringComparer.Ordinal).Any())
        {
            if (ProposedManifestHash == manifestHash) return BotManifestChange.Unchanged;
            Version = checked(Version + 1);
            ProposedManifestJson = manifestJson;
            ProposedManifestHash = manifestHash;
            return BotManifestChange.PendingApproval;
        }

        var retained = granted.Intersect(required.Concat(optional), StringComparer.Ordinal).ToArray();
        if (retained.Length == granted.Length) return ApplyManifest(manifestJson, manifestHash);
        var cap = (long)BotGrantPolicy.Approve(required, optional, retained) & PermissionCap;
        return UpdateGrant(manifestJson, manifestHash, JsonSerializer.Serialize(retained), ChannelsJson, cap,
            ManageableRoleIdsJson);
    }

    public void Enable()
    {
        RequireNotDeleted();
        if (State == BotInstallationState.Active) return;
        InvalidateAuthorization();
        State = BotInstallationState.Active;
    }

    public void Disable()
    {
        RequireNotDeleted();
        if (State == BotInstallationState.Disabled) return;
        InvalidateAuthorization();
        State = BotInstallationState.Disabled;
    }

    public void Delete()
    {
        if (State == BotInstallationState.Deleted) return;
        InvalidateAuthorization();
        State = BotInstallationState.Deleted;
        NamespaceKey = null;
        PermissionCap = 0;
        ChannelsJson = "[]";
        PermissionsJson = "[]";
    }

    public void InvalidateAuthorization()
    {
        var nextGeneration = checked(AuthorizationGeneration + 1);
        var nextVersion = checked(Version + 1);
        AuthorizationGeneration = nextGeneration;
        Version = nextVersion;
    }

    private void RequireNotDeleted()
    {
        if (State == BotInstallationState.Deleted)
            throw new BotRuleException("BotInstallationNotFound", "The installation was deleted.");
    }
}

/// <summary>Reports safe business failures without coupling bot domain rules to HTTP.</summary>
public sealed class BotRuleException(string code, string message, string? fieldPath = null) : Exception(message)
{
    public string Code { get; } = code;
    public string? FieldPath { get; } = fieldPath;
}

/// <summary>Protects local command namespaces independently of editable bot display names.</summary>
public static class BotInstallationRules
{
    public static void RequireNamespace(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 32 || value[0] is < 'a' or > 'z' ||
            value.Any(ch => ch is not (>= 'a' and <= 'z') and not (>= '0' and <= '9') and not '_' and not '-'))
            throw new BotRuleException("BotNamespaceInvalid",
                "Use 1–32 lowercase letters, digits, underscores or hyphens, starting with a letter.");
    }
}
