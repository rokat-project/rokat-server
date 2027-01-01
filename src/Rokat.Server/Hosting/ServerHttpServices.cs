using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.SignalR;
using Rokat.Server.Configuration;
using Rokat.Server.Diagnostics;
using Rokat.Server.Realtime;
using Rokat.Server.Security;

namespace Rokat.Server.Hosting;

/// <summary>Adds HTTP authentication, request limits, JSON settings and realtime transport options.</summary>
internal static class ServerHttpServices
{
    internal static void AddRokatHttp(this IServiceCollection services)
    {
        services.Configure<KestrelServerOptions>(options =>
        {
            options.Limits.MaxConcurrentConnections = 16384;
            options.Limits.MaxConcurrentUpgradedConnections = 8192;
        });
        services.AddProblemDetails();
        services.AddExceptionHandler<RokatExceptionHandler>();
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, RokatAccessAuthenticationHandler>(
                RokatAccessAuthenticationHandler.Scheme, _ => { })
            .AddScheme<AuthenticationSchemeOptions, RokatAdminAuthenticationHandler>(
                RokatAdminAuthenticationHandler.Scheme, _ => { });
        services.AddAuthorizationBuilder()
            .AddPolicy("rokat-user", policy => policy
                .AddAuthenticationSchemes(RokatAccessAuthenticationHandler.Scheme)
                .RequireAuthenticatedUser().RequireClaim(AccessCredentials.ActorKindClaim, "human"))
            .AddPolicy("rokat-bot", policy => policy
                .AddAuthenticationSchemes(RokatAccessAuthenticationHandler.Scheme)
                .RequireAuthenticatedUser().RequireClaim(AccessCredentials.ActorKindClaim, "bot"))
            .AddPolicy("rokat-admin", policy => policy
                .AddAuthenticationSchemes(RokatAdminAuthenticationHandler.Scheme)
                .RequireAuthenticatedUser());
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, RokatAuthorizationMiddlewareResultHandler>();
        services.AddSingleton<ApiProtection>();
        services.AddOptions<ForwardedHeadersOptions>().Configure<RokatOptions>((options, server) =>
        {
            // Empty trust configuration must disable forwarding; clearing both trust lists alone trusts everyone.
            options.ForwardedHeaders = ForwardedHeaders.None;
            options.ForwardLimit = 1;
            options.KnownProxies.Clear();
            options.KnownIPNetworks.Clear();
            if (IPAddress.TryParse(server.TrustedProxyIp, out var proxy))
            {
                options.KnownProxies.Add(proxy.IsIPv4MappedToIPv6 ? proxy.MapToIPv4() : proxy);
                options.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
            }
        });
        services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            options.SerializerOptions.DictionaryKeyPolicy = JsonNamingPolicy.CamelCase;
            options.SerializerOptions.PropertyNameCaseInsensitive = true;
            options.SerializerOptions.WriteIndented = false;
        });
        services.AddSignalR(options =>
            {
                options.EnableDetailedErrors = false;
                options.MaximumReceiveMessageSize = 256 * 1024;
                options.MaximumParallelInvocationsPerClient = 1;
            })
            .AddHubOptions<AppHub>(options => options.AddFilter<SafeAppHubExceptionFilter>())
            .AddHubOptions<DirectMessagesHub>(options =>
            {
                options.MaximumParallelInvocationsPerClient = 1;
                options.AddFilter<SafeAppHubExceptionFilter>();
            })
            .AddHubOptions<Bots.BotHub>(options => options.MaximumParallelInvocationsPerClient = 16);
        services.AddSingleton<DatabaseReadinessLogState>();
        services.AddHealthChecks()
            .AddCheck<DatabaseReadinessHealthCheck>("database", tags: ["ready"]);
    }
}
