using ChannelPermission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Security;

/// <summary>Describes administration requirements alongside their endpoint for the existing profile authentication handler.</summary>
public sealed record AdministrationEndpointAccess(
    string? Section = null,
    ChannelPermission RequiredPermission = ChannelPermission.None,
    bool RequirePanel = true);
