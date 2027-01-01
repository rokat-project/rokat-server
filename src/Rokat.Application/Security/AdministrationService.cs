using Rokat.Application.Channels;
using Rokat.Domain.Operations;
using Rokat.Domain.Security;
using ApplicationAddressPolicy = Rokat.Contracts.Protocol.ApplicationAddressPolicy;

namespace Rokat.Application.Security;

/// <summary>Authorizes server administration through current profile sessions and server permissions.</summary>
public sealed class AdministrationService(
    ISecurityStore store,
    ISecretHasher hasher,
    SessionService profileSessions,
    IChannelAuthorizationStore authorization,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    /// <summary>Reads current panel capabilities without issuing a separate credential.</summary>
    public async Task<AdministrationPrincipal> AuthenticateWorkspaceAsync(string accessToken,
        bool requirePanel = true, string? ipAddress = null,
        CancellationToken cancellationToken = default)
    {
        var profile = await profileSessions.AuthenticateAccessAsync(accessToken, ipAddress, cancellationToken);
        var batch = await authorization.GetEffectiveBatchAsync([profile.UserId], [], cancellationToken);
        var permissions = batch.GetServerPermissions(profile.UserId);
        if (requirePanel && !permissions.HasFlag(ChannelPermission.OpenAdminPanel))
            throw new ConnectionSecurityException("Administrator panel permission is required.", "Forbidden");
        var isCreator = batch.CreatorId is { } creatorId
            ? creatorId == profile.UserId
            : await store.IsCreatorAsync(profile.UserId, cancellationToken);
        return new AdministrationPrincipal(profile.SessionId, profile.UserId,
            isCreator, permissions);
    }

    public async Task<AdministrationPrincipal> AuthenticateRolesSessionAsync(string accessToken,
        CancellationToken cancellationToken = default)
    {
        var principal = await AuthenticateWorkspaceAsync(accessToken, cancellationToken: cancellationToken);
        return !principal.Permissions.HasFlag(ChannelPermission.ManageRoles)
            ? throw new ConnectionSecurityException("Role management permission is required.", "Forbidden")
            : principal;
    }

    /// <summary>Applies the same subsection permission used by client navigation.</summary>
    public async Task<AdministrationPrincipal> AuthenticateSectionAsync(string accessToken, string section,
        string? ipAddress = null,
        CancellationToken cancellationToken = default)
    {
        var principal = await AuthenticateWorkspaceAsync(accessToken, ipAddress: ipAddress, cancellationToken: cancellationToken);
        if (section == "network")
            return principal.IsCreator ? principal : throw new ConnectionSecurityException(
                "Only the creator can manage Rokat Network.", "Forbidden");
        return AdministrationAccessPolicy.CanOpen(section,
            (Rokat.Contracts.Channels.ChannelPermission)principal.Permissions)
            ? principal
            : throw new ConnectionSecurityException("The administrator subsection is not permitted.", "Forbidden");
    }

    public async Task ChangeServerPasswordAsync(ChangeServerPasswordCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var decision = PasswordChangePolicy.Validate(command.Password, command.RevokeExistingSessions);
        await store.RunInTransactionAsync(async ct =>
        {
            var settings = await store.GetConnectionSettingsAsync(ct)
                           ?? throw new ConnectionSecurityException("Server is not initialized.",
                               "ServerNotInitialized");
            await AuthenticateSectionAsync(command.AccessToken, "security", cancellationToken: ct);
            var activeSessions = await store.FindActiveAuthSessionsAsync(_clock.GetUtcNow(), ct);
            await AuthenticateSectionAsync(command.AccessToken, "security", cancellationToken: ct);
            settings.SetPasswordHash(decision.Password is null ? null : hasher.Hash(decision.Password));
            var now = _clock.GetUtcNow();
            foreach (var session in activeSessions)
                if (decision.RevokeExistingSessions) session.Revoke(now);
                else session.UpdatePasswordVersion(settings.PasswordVersion);
        }, cancellationToken);
    }

    public async Task<string> GetConnectionLinkAsync(Uri publicServerUrl, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publicServerUrl);
        var settings = await store.GetServerSettingsAsync(cancellationToken)
                       ?? throw new ConnectionSecurityException("Server is not initialized.", "ServerNotInitialized");
        if (!ApplicationAddressPolicy.IsValidHttpOrigin(publicServerUrl))
            throw new ArgumentException("The server URL must be an HTTP or HTTPS origin.",
                nameof(publicServerUrl));
        var normalized = new UriBuilder(publicServerUrl) { Path = "/" }.Uri;
        return
            $"rokat://connect?v=1&server={Uri.EscapeDataString(normalized.ToString())}&name={Uri.EscapeDataString(settings.Name)}";
    }

    public async Task RenameServerAsync(string name, string accessToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > ServerSettings.MaximumNameLength)
            throw new ArgumentException("The server name is invalid.", nameof(name));
        await store.RunInTransactionAsync(async ct =>
        {
            await AuthenticateMutationAsync(accessToken, "general", ct);
            await store.RenameServerAsync(name.Trim(), ct);
        }, cancellationToken);
    }

    /// <summary>Authorizes and saves all storage rules as one atomic administrative change.</summary>
    public Task SetDataStorageSettingsAsync(int messageDays, int userDays, int avatarDays, int logDays,
        int serviceDays, int minimumFreeDiskPercent, int deviceHistoryDays, string accessToken,
        CancellationToken cancellationToken = default, int? networkRetentionDays = null)
    {
        var policy = new DataStoragePolicy(messageDays, userDays, avatarDays,
            logDays, serviceDays, minimumFreeDiskPercent, deviceHistoryDays);
        return store.RunInTransactionAsync(async ct =>
        {
            await AuthenticateMutationAsync(accessToken, "dataRetention", ct);
            var settings = await store.GetServerSettingsAsync(ct)
                           ?? throw new ConnectionSecurityException("Server is not initialized.",
                               "ServerNotInitialized");
            settings.SetDataStorageSettings(policy);
            if (networkRetentionDays is { } days)
                (await store.GetNetworkSettingsAsync(ct)).SetRetentionDays(days);
        }, cancellationToken);
    }

    private async Task AuthenticateMutationAsync(string accessToken, string section, CancellationToken ct)
    {
        await store.GetConnectionSettingsAsync(ct);
        var actor = await AuthenticateSectionAsync(accessToken, section, cancellationToken: ct);
        await store.LockAuthSessionAsync(actor.UserId, actor.SessionId, ct);
        await AuthenticateSectionAsync(accessToken, section, cancellationToken: ct);
    }
}

/// <summary>Identifies the current profile session and its independently evaluated administration capabilities.</summary>
public sealed record AdministrationPrincipal(
    Guid SessionId,
    Guid UserId,
    bool IsCreator,
    ChannelPermission Permissions);
