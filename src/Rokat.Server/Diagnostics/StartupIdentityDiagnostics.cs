using System.Security.Cryptography;
using Rokat.Contracts.Transport;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Server.Diagnostics;

/// <summary>Reports only the public, verified instance fingerprint during normal server startup.</summary>
internal static class StartupIdentityDiagnostics
{
    public static async Task InitializeAsync(DatabaseInitializer initializer, string initialName,
        ServerInstance instance, Func<TransportKeys> ingressKeys, Serilog.ILogger logger,
        CancellationToken cancellationToken)
    {
        var validated = await initializer.InitializeAsync(initialName, cancellationToken);
        // Resolve the serving singleton only after the initial DB/key file has been created and verified.
        var identity = ingressKeys().Identity;
        if (identity != validated)
            throw new InvalidDataException("Transport identity does not match the database.");
        instance.Initialize(identity.InstanceId);
        var fingerprint = string.Join(":", SHA256.HashData(Convert.FromBase64String(identity.PublicKey))
            .Select(value => value.ToString("X2")));
        logger.Information("Server identity fingerprint (SHA-256): {Fingerprint:l}", fingerprint);
    }
}
