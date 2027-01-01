namespace Rokat.Application.Security;

/// <summary>Represents a safe application-level failure in a connection or session flow.</summary>
public class ConnectionSecurityException(string message, string code, Exception? innerException = null)
    : InvalidOperationException(message, innerException)
{
    public string Code { get; } = code;
}

/// <summary>Indicates that a configured server password was omitted.</summary>
public sealed class ServerPasswordRequiredException()
    : ConnectionSecurityException("A server password is required.", "ServerPasswordRequired");

/// <summary>Indicates that a supplied server password is incorrect.</summary>
public sealed class InvalidServerPasswordException()
    : ConnectionSecurityException("The server password is invalid.", "InvalidServerPassword");

/// <summary>Indicates that a profile secret is invalid or no longer maps to a profile.</summary>
public sealed class InvalidProfileCredentialException()
    : ConnectionSecurityException("The profile secret is invalid.", "InvalidProfileCredential");

/// <summary>Indicates that an access or refresh credential cannot be used.</summary>
public class SessionSecurityException(string message, string code) : ConnectionSecurityException(message, code);

/// <summary>Indicates that a session credential has expired or is invalid.</summary>
public sealed class SessionExpiredException()
    : SessionSecurityException("The session credential is expired or invalid.", "SessionExpired");

/// <summary>Indicates that a session family was explicitly revoked.</summary>
public sealed class SessionRevokedException()
    : SessionSecurityException("The session has been revoked.", "SessionRevoked");

/// <summary>Indicates that admission or a session was rejected by an active administrator ban.</summary>
public sealed class BannedException(DateTimeOffset? expiresAt = null)
    : SessionSecurityException("The connection is blocked by an administrator.", "Banned")
{
    public DateTimeOffset? ExpiresAt { get; } = expiresAt;
}
