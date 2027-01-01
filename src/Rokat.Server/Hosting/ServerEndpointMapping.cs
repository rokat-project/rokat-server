using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Rokat.Application.Files;
using Rokat.Application.Media;
using Rokat.Application.Operations;
using Rokat.Server.Bots;
using Rokat.Server.Catalog;
using Rokat.Server.Channels;
using Rokat.Server.Configuration;
using Rokat.Server.Diagnostics;
using Rokat.Server.DirectMessages;
using Rokat.Server.Files;
using Rokat.Server.Media.Sfu;
using Rokat.Server.Network;
using Rokat.Server.Realtime;
using Rokat.Server.Security;
using tusdotnet;
using tusdotnet.Models;

namespace Rokat.Server.Hosting;

/// <summary>Applies the request pipeline and maps HTTP, file and realtime endpoints.</summary>
internal static class ServerEndpointMapping
{
    internal static void MapRokatApi(this WebApplication app, RokatOptions settings)
    {
        app.UseRokatTransport();
        app.UseMiddleware<SafeRequestLoggingMiddleware>();
        app.UseExceptionHandler();
        var maintenance = new StartupMaintenanceGate(settings.DataDirectory);
        if (maintenance.IsClosed)
        {
            maintenance.ProbeStorage(settings.Files.RootDirectory);
            app.Use(maintenance.InvokeAsync);
        }
        app.UseMiddleware<MultipartTemporaryFileMiddleware>();
        app.UseWebSockets();
        app.UseMiddleware<ProtectionIngressMiddleware>();
        app.UseMiddleware<JsonBodySizeMiddleware>();
        app.UseMiddleware<RequestDatabaseConnectionMiddleware>();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseMiddleware<ProtectionProfileMiddleware>();
        app.UseMiddleware<BotRouteAccessMiddleware>();

        var api = app.MapGroup("").WithGroupName("api-v1")
            .AddEndpointFilter<RequestDatabaseConnectionFilter>()
            .AddEndpointFilter<RokatRouteAuthorizationFilter>();
        var admin = app.MapGroup("").WithGroupName("api-v1-admin")
            .RequireAuthorization("rokat-admin")
            .AddEndpointFilter<RequestDatabaseConnectionFilter>();
        var channels = app.MapGroup("").WithGroupName("api-v1-channels")
            .AddEndpointFilter<RequestDatabaseConnectionFilter>()
            .AddEndpointFilter<RokatRouteAuthorizationFilter>();

        api.MapGet(ProtocolConstants.ServerInfoPath,
            async (ServerInfoService service, MediaOptions media, CancellationToken cancellationToken) =>
            {
                var info = await service.GetAsync(cancellationToken);
                return PublicServerInfo.Create(info, media.Enabled);
            });
        app.MapGet(ProtocolConstants.ServerPingPath, (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!Guid.TryParseExact(context.Request.Query["nonce"], "N", out var nonce)) return Results.BadRequest();
            context.Response.Headers["X-Rokat-Ping"] = nonce.ToString("N");
            return Results.NoContent();
        }).AllowAnonymous();
        api.MapConnectionEndpoints();
        api.MapDeviceEndpoints();
        api.MapNetworkEndpoints(admin);
        api.MapBotInstallationEndpoints();
        api.MapBotRuntimeEndpoints();
        api.MapBotMediaEndpoints();
        api.MapAutomationAvatarEndpoints();
        api.MapBotResourceEndpoints();
        api.MapIncomingWebhookEndpoints();
        api.MapMemberDirectoryEndpoints();
        api.MapDirectMessageEndpoints();
        api.MapNewsEndpoints(admin);
        api.MapMemberModerationEndpoints();
        api.MapProfileEndpoints();
        admin.MapBanAdministrationEndpoints();
        channels.MapTextChannelEndpoints();
        channels.MapForumEndpoints();
        channels.MapServerEmojiEndpoints();
        channels.MapAutoModEndpoints();
        channels.MapLinkPreviewEndpoints();
        admin.MapAdministrationEndpoints();
        api.MapServerAppearanceEndpoints();
        api.MapServerSetupEndpoints();
        admin.MapServerMetricsEndpoints();
        admin.MapAdminRuntimeSettingsEndpoints();
        admin.MapAdministrationChannelEndpoints();
        api.MapFileEndpoints();
        admin.MapFileAdminEndpoints();
        channels.MapMediaSessionEndpoints();
        SfuSignalingGateway.Map(app);
        channels.MapVoiceModerationEndpoints();
        channels.MapVoicePresenceEndpoints();
        channels.MapVoiceChannelSettingsEndpoints();
        api.MapServerMediaQualityEndpoints();
        api.MapAfkEndpoints();
        app.MapTus("/api/v1/files/tus", httpContext =>
                Task.FromResult<DefaultTusConfiguration?>(TusFileEndpoints.Create(
                    httpContext, Path.Combine(settings.Files.RootDirectory, "uploads"),
                    httpContext.RequestServices.GetRequiredService<IFileBlobStore>().MaximumFileSizeBytes,
                    TimeSpan.FromHours(settings.Files.UnfinishedUploadHours))))
            .RequireAuthorization("rokat-user");
        app.MapHub<AppHub>(ProtocolConstants.AppHubPath, options => options.CloseOnAuthenticationExpiration = true)
            .RequireAuthorization("rokat-user");
        app.MapHub<DirectMessagesHub>(DirectMessageLimits.DirectMessagesHubPath,
                options => options.CloseOnAuthenticationExpiration = true)
            .RequireAuthorization("rokat-user");
        app.MapHub<BotHub>("/hubs/v1/bots").RequireAuthorization("rokat-bot");
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = registration => registration.Tags.Contains("ready")
        });
        app.MapGet("/.well-known/rokat-catalog", async (CatalogPublicationStateStore state,
            ICatalogPublicationSource catalog, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var proof = await CatalogProofEndpoint.CreateAsync(state, settings.PublicServerUrl,
                context.Request.Query["challenge"], async token =>
                {
                    var current = await catalog.ReadAsync(token);
                    if (current is not { Enabled: true, PasswordRequired: false }) return false;
                    try { current.Validate(); }
                    catch (ArgumentException) { return false; }
                    return true;
                }, ct);
            return proof is null ? Results.NotFound() : Results.Ok(new CatalogProofResponse(proof));
        }).AllowAnonymous();
    }
}
