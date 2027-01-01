namespace Rokat.Application.Security;

/// <summary>Authenticates, logs out and revokes persistent profile sessions.</summary>
public sealed class SessionService(
    ISecurityStore store,
    ITokenDigest hasher,
    TimeProvider? timeProvider = null,
    IBanAdmission? banAdmission = null)
{
    private readonly ISecurityStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly ITokenDigest _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>Allows only the permanent creator to use authenticated endpoints before initial setup completes.</summary>
    public async Task EnsureServerSetupAccessAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var settings = await _store.GetServerSetupAccessAsync(cancellationToken)
                       ?? throw new ConnectionSecurityException("Server is not initialized.",
                           "ServerNotInitialized");
        if (!settings.SetupCompleted && settings.CreatorUserId != userId)
            throw new ConnectionSecurityException("The server is waiting for its creator to finish setup.",
                "ServerSetupRequired");
    }

    public Task LogoutAsync(string? sessionToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionToken)) return Task.CompletedTask;
        (string Selector, string Verifier) parts;
        try
        {
            parts = OpaqueCredential.Parse(sessionToken, "session token");
        }
        catch (ConnectionSecurityException)
        {
            return Task.CompletedTask;
        }

        return _store.RunInTransactionAsync(async ct =>
        {
            var session = await _store.FindAuthSessionByAccessSelectorAsync(parts.Selector, ct);
            if (session is not null)
                session = await _store.LockAuthSessionAsync(session.UserId, session.Id, ct);
            if (session is not null && session.AccessTokenSelector == parts.Selector &&
                _hasher.Verify(parts.Verifier, session.AccessTokenHash))
                session.Revoke(_timeProvider.GetUtcNow());
        }, cancellationToken);
    }

    public async Task<SessionPrincipal> AuthenticateAccessAsync(string sessionToken,
        string? ipAddress = null,
        CancellationToken cancellationToken = default)
    {
        (string Selector, string Verifier) parts;
        try
        {
            parts = OpaqueCredential.Parse(sessionToken, "session token");
        }
        catch (ConnectionSecurityException)
        {
            throw new SessionExpiredException();
        }

        var session = await _store.FindAuthSessionByAccessSelectorAsync(parts.Selector, cancellationToken);
        if (session is null || !_hasher.Verify(parts.Verifier, session.AccessTokenHash))
            throw new SessionExpiredException();
        var now = _timeProvider.GetUtcNow();
        if (session.RevokedAt.HasValue) throw new SessionRevokedException();
        if (!session.IsUsable(now)) throw new SessionExpiredException();
        if (banAdmission is not null)
        {
            var ban = await banAdmission.CheckAsync(
                new BanRequestContext(session.UserId, ipAddress, HardwareFingerprint.Empty, session.Id), now,
                cancellationToken);
            if (ban.IsBanned) throw new BannedException(ban.ExpiresAt);
        }

        await EnsureServerSetupAccessAsync(session.UserId, cancellationToken);

        var device = session.DeviceId is { } deviceId
            ? await _store.FindUserDeviceAsync(session.UserId, deviceId, cancellationToken)
            : null;
        if (session.DeviceId.HasValue && (device is null || device.RevokedAt.HasValue))
            throw new SessionRevokedException();
        return new SessionPrincipal(session.UserId, session.Id, session.PasswordVersion,
            ExpiresAt: session.AccessExpiresAt, DeviceId: session.DeviceId, DeviceName: device?.Name);
    }
}
