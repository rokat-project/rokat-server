using Rokat.Domain.Security;

namespace Rokat.Application.Security;

public sealed record ConnectCommand(
    Guid InstanceId,
    string DisplayName,
    string? ServerPassword,
    string? ProfileSecret,
    HardwareFingerprint? HardwareFingerprint = null,
    string? IpAddress = null,
    string? ConnectionLinkCode = null,
    PresencePreference? SelectedPresence = null,
    string? ClientVersion = null,
    Guid DeviceId = default,
    string? DeviceSecret = null,
    string? DeviceName = null,
    string? ProfileIdentityPublicKey = null)
{
    public override string ToString() => $"{nameof(ConnectCommand)} {{ InstanceId = {InstanceId:D}, DeviceId = {DeviceId:D} }}";
}

/// <summary>Carries the session credential without including it in diagnostic text.</summary>
public sealed record SessionCredential(
    string SessionToken,
    DateTimeOffset ExpiresAt,
    long PasswordVersion,
    Guid UserId,
    Guid SessionId)
{
    public override string ToString() => $"{nameof(SessionCredential)} {{ SessionId = {SessionId:D} }}";
}

public sealed record ConnectResult(
    Guid UserId,
    string DisplayName,
    string? ProfileSecret,
    SessionCredential Session,
    bool SetupCompleted = false,
    bool SetupRequired = false,
    Guid DeviceId = default)
{
    public override string ToString() => $"{nameof(ConnectResult)} {{ UserId = {UserId:D}, DeviceId = {DeviceId:D} }}";
}

public sealed record ChangeServerPasswordCommand(
    string? Password,
    bool RevokeExistingSessions,
    string AccessToken);
