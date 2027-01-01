namespace Rokat.Infrastructure.Security;

/// <summary>Identifies a live API owner so local credential commands can report a fixed, safe stop-server instruction.</summary>
public sealed class TokenCredentialVolumeInUseException(Exception innerException)
    : InvalidOperationException(
        "The server secret volume is in use. Stop the server before running a local rotation command.", innerException);
