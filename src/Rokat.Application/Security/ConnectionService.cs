using System.Security.Cryptography;
using System.Text;
using Rokat.Domain.Operations;
using Rokat.Domain.Security;

namespace Rokat.Application.Security;

/// <summary>Coordinates password-gated profile lookup/creation and initial session issuance.</summary>
public sealed class ConnectionService(
    ISecurityStore store,
    ISecretHasher hasher,
    ITokenDigest tokenDigest,
    ITokenGenerator tokenGenerator,
    SecurityServiceOptions? options = null,
    TimeProvider? timeProvider = null,
    IBanAdmission? banAdmission = null,
    ISessionFingerprintRecorder? fingerprintRecorder = null,
    ConnectionLinkService? connectionLinks = null,
    IRealtimeConnectionRegistry? realtime = null)
{
    private readonly ISecurityStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly ISecretHasher _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
    private readonly ITokenDigest _tokenDigest = tokenDigest ?? throw new ArgumentNullException(nameof(tokenDigest));

    private readonly ITokenGenerator _tokenGenerator =
        tokenGenerator ?? throw new ArgumentNullException(nameof(tokenGenerator));

    private readonly SecurityServiceOptions _options = options ?? new SecurityServiceOptions();
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<ConnectResult> ConnectAsync(ConnectCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        using var admission = command.ConnectionLinkCode is null
            ? null
            : await (connectionLinks ??
                     throw new ConnectionSecurityException("Connection links are unavailable.", "InvalidRequest"))
                .EnterAdmissionAsync(cancellationToken);
        var (result, deviceAdded) = await _store.RunInTransactionAsync(
            ct => ConnectInTransactionAsync(command, ct), cancellationToken);
        if (deviceAdded && realtime is not null)
            await realtime.NotifyDeviceListChangedAsync(result.UserId);
        return result;
    }

    private async Task<(ConnectResult Result, bool DeviceAdded)> ConnectInTransactionAsync(
        ConnectCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var settings = await _store.GetConnectionSettingsAsync(cancellationToken)
                       ?? throw new ConnectionSecurityException("Server is not initialized.", "ServerNotInitialized");
        if (settings.InstanceId != command.InstanceId)
            throw new ConnectionSecurityException("The server instance does not match the connection link.",
                "InvalidInstance");

        VerifyServerPassword(settings, command.ServerPassword);
        cancellationToken.ThrowIfCancellationRequested();

        var evidence = new BanRequestContext(null, command.IpAddress,
            command.HardwareFingerprint ?? HardwareFingerprint.Empty, ClientVersion: command.ClientVersion);
        var admission = banAdmission is null
            ? BanCheckResult.Allowed
            : await banAdmission.CheckAsync(evidence, _timeProvider.GetUtcNow(), cancellationToken);
        if (admission.IsBanned) throw new BannedException(admission.ExpiresAt);

        User user;
        string? newProfileSecret = null;
        if (string.IsNullOrWhiteSpace(command.ProfileSecret))
        {
            user = new User(Guid.NewGuid(), NormalizeDisplayName(command.DisplayName));
            user.RecordJoinedAt(_timeProvider.GetUtcNow());
            var profile = CreateProfileCredential(user.Id, out newProfileSecret);
            await _store.AddUserAsync(user, cancellationToken);
            await _store.AddProfileCredentialAsync(profile, cancellationToken);
        }
        else
        {
            (string Selector, string Verifier) profileParts;
            try
            {
                profileParts = OpaqueCredential.Parse(command.ProfileSecret, "profile secret");
            }
            catch (ConnectionSecurityException)
            {
                throw new InvalidProfileCredentialException();
            }

            var profile = await _store.LockProfileCredentialAsync(profileParts.Selector, cancellationToken);
            if (profile is null || !_tokenDigest.VerifyPersistent(profileParts.Verifier, profile.VerifierHash))
                throw new InvalidProfileCredentialException();
            user = await _store.FindUserAsync(profile.UserId, cancellationToken)
                   ?? throw new InvalidProfileCredentialException();
        }

        if (banAdmission is not null)
        {
            admission = await banAdmission.CheckAsync(evidence with { UserId = user.Id }, _timeProvider.GetUtcNow(),
                cancellationToken);
            if (admission.IsBanned) throw new BannedException(admission.ExpiresAt);
        }

        if (settings is { SetupCompleted: false, CreatorUserId: { } creatorId } && creatorId != user.Id)
            throw new ConnectionSecurityException("The server is waiting for its creator to finish setup.",
                "ServerSetupRequired");

        var linkId = command.ConnectionLinkCode is { } code
            ? await connectionLinks!.RecordAdmissionAsync(code, user.Id, cancellationToken)
            : (Guid?)null;
        if (newProfileSecret is not null) user.RecordJoinSource(linkId);

        // A saved choice belongs to the server profile. A new installation's default cannot reveal it.
        if (newProfileSecret is not null && command.SelectedPresence is { } presence) user.SetPresence(presence);

        var setupCompleted = !settings.CreatorUserId.HasValue;
        if (setupCompleted)
            await _store.ClaimCreatorAsync(user.Id, cancellationToken);

        var deviceId = command.DeviceId == Guid.Empty ? Guid.NewGuid() : command.DeviceId;
        var deviceSecret = command.DeviceSecret;
        if (command.DeviceId == Guid.Empty && string.IsNullOrWhiteSpace(deviceSecret))
            deviceSecret = _tokenGenerator.GenerateBase64Url(32);
        if (command.ProfileIdentityPublicKey is { } identityPublicKey)
            ValidateProfileIdentityPublicKey(identityPublicKey);
        var device = await _store.FindUserDeviceAsync(user.Id, deviceId, cancellationToken);
        var deviceAdded = device is null;
        if (device is not null)
        {
            if (device.RevokedAt.HasValue || string.IsNullOrWhiteSpace(command.DeviceSecret) ||
                !_tokenDigest.VerifyPersistent(command.DeviceSecret, device.DeviceSecretHash))
                throw new ConnectionSecurityException("Device credentials are invalid.", "InvalidDeviceCredential");
            device.MarkSeen(_timeProvider.GetUtcNow());
            if (command.ProfileIdentityPublicKey is { } publicKey)
            {
                ValidateProfileIdentityForProfile(await _store.FindUserDevicesAsync(user.Id, cancellationToken), publicKey);
                try { device.SetProfileIdentityPublicKey(publicKey); }
                catch (InvalidOperationException)
                {
                    throw new ConnectionSecurityException("The profile identity key changed.", "DeviceIdentityChanged");
                }
            }
        }
        else
        {
            // A profile credential can enroll a restored installation. The installation secret is still
            // mandatory for every later use of this DeviceId and is never issued by the server.
            if ((string.IsNullOrWhiteSpace(command.ProfileSecret) && newProfileSecret is null) ||
                string.IsNullOrWhiteSpace(deviceSecret))
                throw new ConnectionSecurityException("A profile credential is required to register this device.",
                    "InvalidDeviceCredential");
            var name = string.IsNullOrWhiteSpace(command.DeviceName) ? "Новое устройство" : command.DeviceName;
            var deviceSecretHash = _tokenDigest.Hash(deviceSecret);
            if (command.ProfileIdentityPublicKey is { } publicKey)
                ValidateProfileIdentityForProfile(await _store.FindUserDevicesAsync(user.Id, cancellationToken), publicKey);
            device = new UserDevice(deviceId, user.Id, name, deviceSecretHash,
                command.ProfileIdentityPublicKey, _timeProvider.GetUtcNow());
            await _store.AddUserDeviceAsync(device, cancellationToken);
        }

        var session = CreateSession(user.Id, settings.PasswordVersion, deviceId, out var tokens);
        await _store.AddAuthSessionAsync(session, cancellationToken);
        if (fingerprintRecorder is not null)
            await fingerprintRecorder.RecordAsync(session.Id, user.Id, evidence with { UserId = user.Id },
                _timeProvider.GetUtcNow(), cancellationToken);
        await _store.RecordProfileActivityAsync(user, _timeProvider.GetUtcNow(), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return (new ConnectResult(user.Id, user.DisplayName, newProfileSecret, tokens, setupCompleted,
            SetupRequired: !settings.SetupCompleted, DeviceId: deviceId), deviceAdded);
    }

    private void VerifyServerPassword(ServerSettings settings, string? password)
    {
        var hash = settings.BootstrapPasswordHash ?? settings.ServerPasswordHash;
        if (!settings.CreatorUserId.HasValue && settings.BootstrapPasswordHash is null)
            throw new ConnectionSecurityException("Initial setup is not initialized.", "ServerNotInitialized");
        if (hash is null) return;
        if (string.IsNullOrWhiteSpace(password)) throw new ServerPasswordRequiredException();
        if (!_hasher.Verify(password, hash)) throw new InvalidServerPasswordException();
    }

    private ProfileCredential CreateProfileCredential(Guid userId, out string secret)
    {
        var credential =
            OpaqueCredential.Create(_tokenGenerator, _tokenDigest, out secret);
        return new ProfileCredential(userId, credential.Selector, credential.VerifierHash);
    }

    private AuthSession CreateSession(Guid userId, long passwordVersion, Guid deviceId,
        out SessionCredential tokens)
    {
        var now = _timeProvider.GetUtcNow();
        var credential = OpaqueCredential.Create(_tokenGenerator, _tokenDigest, out var sessionToken);
        var expiresAt = now.Add(_options.SessionLifetime);
        var sessionId = Guid.NewGuid();
        var session = AuthSession.Start(sessionId, userId, passwordVersion, credential.Selector,
            credential.VerifierHash, expiresAt, deviceId);
        tokens = new SessionCredential(sessionToken, expiresAt, passwordVersion, userId, sessionId);
        return session;
    }

    private static void ValidateProfileIdentityPublicKey(string key)
    {
        try
        {
            var bytes = Convert.FromBase64String(key);
            using var identity = ECDsa.Create();
            identity.ImportSubjectPublicKeyInfo(bytes, out var read);
            if (read != bytes.Length || identity.KeySize != 256) throw new FormatException();
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException or ArgumentException)
        {
            throw new ConnectionSecurityException("The profile identity public key is invalid.", "InvalidDeviceCredential");
        }
    }

    private static void ValidateProfileIdentityForProfile(IReadOnlyList<UserDevice> devices, string key)
    {
        var known = devices.FirstOrDefault(device => device.ProfileIdentityPublicKey is not null)
            ?.ProfileIdentityPublicKey;
        if (known is null) return;
        var expected = Encoding.UTF8.GetBytes(known);
        var actual = Encoding.UTF8.GetBytes(key);
        if (expected.Length != actual.Length || !CryptographicOperations.FixedTimeEquals(expected, actual))
            throw new ConnectionSecurityException("The profile identity key changed.", "DeviceIdentityChanged");
    }

    private static string NormalizeDisplayName(string name)
    {
        return string.IsNullOrWhiteSpace(name) ? "Гость" : name.Trim();
    }
}
