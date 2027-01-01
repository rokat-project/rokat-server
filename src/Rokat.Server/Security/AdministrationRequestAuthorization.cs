using Rokat.Application.Security;
using ChannelPermission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Security;

/// <summary>Evaluates endpoint administration requirements afresh at every request authorization checkpoint.</summary>
internal static class AdministrationRequestAuthorization
{
    internal static async Task<AdministrationPrincipal> RequireCurrentAsync(HttpContext context,
        AdministrationService administration, string accessToken, CancellationToken cancellationToken)
    {
        // Do not reuse HttpContext.Items: revocation, expiry and permission changes must remain observable here.
        var access = context.GetEndpoint()?.Metadata.GetMetadata<AdministrationEndpointAccess>();
        var ipAddress = context.Connection.RemoteIpAddress?.ToString();
        var principal = access?.Section is { } section
            ? await administration.AuthenticateSectionAsync(accessToken, section, ipAddress, cancellationToken)
            : await administration.AuthenticateWorkspaceAsync(accessToken,
                access?.RequirePanel ?? true, ipAddress, cancellationToken);
        var required = access?.RequiredPermission ?? ChannelPermission.None;
        return (principal.Permissions & required) != required
            ? throw new ConnectionSecurityException("The participant action is not permitted.", "Forbidden")
            : principal;
    }
}
