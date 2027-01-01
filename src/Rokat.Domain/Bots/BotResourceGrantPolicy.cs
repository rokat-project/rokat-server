using Rokat.Domain.Channels;

namespace Rokat.Domain.Bots;

/// <summary>Protects creator and administrative capabilities from bot role assignment and channel overwrites.</summary>
public static class BotResourceGrantPolicy
{
    public const ChannelPermission ProtectedPermissions = ChannelPermission.ActOnAdministration |
                                                          ChannelPermission.OpenAdminPanel |
                                                          ChannelPermission.ManageIntegrations |
                                                          ChannelPermission.ManageServerSettings |
                                                          ChannelPermission.ManageServerAppearance |
                                                          ChannelPermission.ManageConnectionLinks |
                                                          ChannelPermission.ManageMediaSettings |
                                                          ChannelPermission.ManageStorageLimits |
                                                          ChannelPermission.ManageDataRetention |
                                                          ChannelPermission.ManageAutoMod |
                                                          ChannelPermission.ViewDiagnostics;
}
