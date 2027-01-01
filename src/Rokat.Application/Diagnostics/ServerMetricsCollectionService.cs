using Rokat.Application.Security;

namespace Rokat.Application.Diagnostics;

/// <summary>Authorizes collection settings and applies durable changes through the runtime publication boundary.</summary>
public sealed class ServerMetricsCollectionService(
    AdministrationService administration,
    IServerMetricsCollectionSettingsStore settings,
    ServerMetricsCollectionControl collection)
{
    public async Task UpdateAsync(string token, UpdateServerMetricsCollectionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.RequestId == Guid.Empty)
            throw new ArgumentException("A request identity is required.", nameof(request));
        var principal = await administration.AuthenticateSectionAsync(token, "diagnostics", cancellationToken: cancellationToken);
        if (!principal.Permissions.HasFlag(ChannelPermission.ManageServerSettings))
            throw new ConnectionSecurityException("Server settings management permission is required.",
                ApiErrorCodes.Forbidden);

        await collection.UpdateAsync(request.Enabled,
            ct => settings.UpdateAsync(principal.SessionId, request, ct), cancellationToken);
    }
}
