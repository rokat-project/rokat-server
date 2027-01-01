using System.Net;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Rokat.Contracts.Transport;
using Rokat.Server.Configuration;

namespace Rokat.Server.Hosting;

internal enum EntryKind { Verified, Health, Proxy }
internal sealed record TransportEntry(EntryKind Kind, Uri? Origin = null);

/// <summary>Separates internal health, raw Noise and TLS upgrade traffic before any application endpoint can run.</summary>
internal sealed class RokatIngress
{
    private readonly Uri _primary;
    private readonly IPAddress? _proxy;
    private readonly UpgradeListener _upgrades = new();
    private readonly int _managementPort;

    internal RokatIngress(RokatOptions settings)
    {
        _primary = new Uri(settings.PublicServerUrl);
        _managementPort = settings.ManagementPort;
        if (_primary.Scheme == Uri.UriSchemeHttps)
        {
            if (!IPAddress.TryParse(settings.TrustedProxyIp, out var ip) ||
                !IsProxyAddress(ip, settings.TrustedProxyIp))
                throw new RokatConfigurationException("Rokat:TrustedProxyIp", "configuration_proxy_required",
                    "Specify the exact IP address of the HTTPS reverse proxy.");
            _proxy = Normalize(ip);
        }
        else if (settings.TrustedProxyIp is not null)
            throw new RokatConfigurationException("Rokat:TrustedProxyIp", "configuration_proxy_invalid",
                "Remove the trusted proxy address when using Noise.");
    }

    private static bool IsProxyAddress(IPAddress address, string value)
    {
        if (value.Contains('%') || address.Equals(IPAddress.IPv6Any) || address.IsIPv6Multicast)
            return false;
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
            address.ToString() != value) return false;
        var normalized = Normalize(address);
        return normalized.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
               normalized.GetAddressBytes()[0] is > 0 and < 224;
    }

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    internal void Configure(WebApplicationBuilder builder)
    {
        var url = builder.Configuration["urls"];
        var ports = builder.Configuration["HTTP_PORTS"] ?? "8080";
        var endpoint = BindingAddress.Parse(string.IsNullOrWhiteSpace(url) ? "http://*:" + ports : url);
        if (endpoint.Scheme != "http" || !string.IsNullOrEmpty(endpoint.PathBase) ||
            endpoint.Port is <= 0 or > 65535 || endpoint.Port == _managementPort ||
            _managementPort is < 0 or > 65535)
            throw new RokatConfigurationException("ASPNETCORE_URLS", "configuration_listener_invalid",
                "Specify one HTTP bind for Noise or the isolated proxy backend.");
        if (_proxy is not null) builder.Services.AddSingleton<IConnectionListenerFactory>(_upgrades);

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, _managementPort, listen => Mark(listen, EntryKind.Health));
            var address = endpoint.Host switch
            {
                "*" or "+" => IPAddress.IPv6Any,
                "localhost" => IPAddress.Loopback,
                _ => IPAddress.Parse(endpoint.Host.Trim('[', ']'))
            };
            options.Listen(address, endpoint.Port, listen =>
            {
                listen.Protocols = HttpProtocols.Http1;
                if (_primary.Scheme == "http")
                {
                    listen.Use(next => connection => AcceptNoiseAsync(connection,
                        options.ApplicationServices.GetRequiredService<TransportKeys>(), next));
                }
                else
                {
                    Mark(listen, EntryKind.Proxy);
                }
            });
            if (_proxy is not null)
                options.Listen(_upgrades, listen => listen.Protocols = HttpProtocols.Http1);
        });
    }

    private void Mark(ListenOptions listen, EntryKind kind)
    {
        listen.Protocols = HttpProtocols.Http1;
        listen.Use(next => connection =>
        {
            if (kind == EntryKind.Proxy && (connection.RemoteEndPoint is not IPEndPoint peer ||
                !Normalize(peer.Address).Equals(_proxy))) return Task.CompletedTask;
            connection.Features.Set(new TransportEntry(kind));
            return next(connection);
        });
    }

    private async Task AcceptNoiseAsync(ConnectionContext connection, TransportKeys keys, ConnectionDelegate next)
    {
        var original = connection.Transport;
        try
        {
            VerifiedChannel verified;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                verified = await RokatTransport.AcceptAsync(TransportPipe.AsStream(original), keys, [_primary],
                    upgradedTls: false, timeout.Token, applicationEndpoint: true);
            }

            await using var stream = verified.Stream;
            if (!await ApplicationAddressPolicy.IsSupportedHostAsync(verified.Origin, connection.ConnectionClosed)) return;
            connection.Features.Set(new TransportEntry(EntryKind.Verified, verified.Origin));
            connection.Transport = new TransportPipe(stream);
            try { await next(connection); }
            finally
            {
                await connection.Transport.Output.CompleteAsync();
                await connection.Transport.Input.CompleteAsync();
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
        {
            connection.Abort();
        }
        finally { connection.Transport = original; }
    }

    internal async Task ProcessAsync(HttpContext context, RequestDelegate next)
    {
        var entry = context.Features.Get<TransportEntry>();
        var request = context.Request;
        var path = request.Path;
        var health = path.Value is "/health/live" or "/health/ready";
        if (entry is { Kind: EntryKind.Health })
        {
            if (health && HttpMethods.IsGet(request.Method)) await next(context);
            else context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (entry is null || health)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (entry is { Kind: EntryKind.Verified, Origin: { } origin })
        {
            if (!HostMatches(request, origin) || origin != _primary)
            {
                context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
                return;
            }
            request.Headers.Remove("X-Forwarded-For");
            request.Headers.Remove("X-Forwarded-Proto");
            request.Scheme = origin.Scheme;
            if (RequiresCurrentAddress(path) &&
                !await ApplicationAddressPolicy.IsSupportedHostAsync(_primary, context.RequestAborted))
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            await next(context);
            return;
        }

        if (entry.Kind != EntryKind.Proxy || _proxy is null ||
            request.Headers["X-Forwarded-Proto"].ToString() != "https")
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        request.Scheme = "https";
        if (path.StartsWithSegments("/api/v1/incoming-webhooks") &&
            HostMatches(request, _primary) &&
            await ServerAddressPolicy.IsSupportedHostAsync(_primary, context.RequestAborted))
        {
            await next(context);
            return;
        }

        var target = _primary;
        if (!HostMatches(request, target) || path != RokatTransport.UpgradePath || !HttpMethods.IsGet(request.Method) ||
            request.QueryString.HasValue || request.ContentLength is > 0 || request.Headers.ContainsKey("Transfer-Encoding") ||
            !string.Equals(request.Headers.Upgrade, RokatTransport.UpgradeProtocol, StringComparison.OrdinalIgnoreCase) ||
            context.Features.Get<IHttpUpgradeFeature>() is not { IsUpgradableRequest: true } upgrade)
        {
            context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
            return;
        }

        if (!await ApplicationAddressPolicy.IsSupportedHostAsync(target, context.RequestAborted))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        context.Response.Headers.Upgrade = RokatTransport.UpgradeProtocol;
        await using var raw = await upgrade.UpgradeAsync();
        try
        {
            VerifiedChannel verified;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                verified = await RokatTransport.AcceptAsync(raw, context.RequestServices.GetRequiredService<TransportKeys>(),
                    [target], upgradedTls: true, timeout.Token, applicationEndpoint: true);
            }
            await _upgrades.ServeAsync(context, verified);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
        {
            context.Abort();
        }
    }

    internal static bool RequiresCurrentAddress(PathString path) =>
        path.StartsWithSegments("/api/v1/admin/network") || path.StartsWithSegments("/api/v1/network") ||
        path.StartsWithSegments(ProtocolConstants.AdminConnectionLinkPath) ||
        path.StartsWithSegments("/api/v1/admin/connection-links") ||
        path == "/.well-known/rokat-catalog" || path == ProtocolConstants.ServerInfoPath;

    private static bool HostMatches(HttpRequest request, Uri origin) =>
        string.Equals(request.Host.Host.Trim('[', ']').TrimEnd('.'), origin.IdnHost,
            StringComparison.OrdinalIgnoreCase) &&
        (request.Host.Port ?? (origin.Scheme == "https" ? 443 : 80)) == origin.Port;
}

/// <summary>Registers the application gate separately from the connection middleware and internal health listener.</summary>
internal static class RokatIngressExtensions
{
    internal static void AddRokatTransport(this WebApplicationBuilder builder, RokatOptions settings)
    {
        var ingress = new RokatIngress(settings);
        builder.Services.AddSingleton(ingress);
        ingress.Configure(builder);
    }

    internal static void UseRokatTransport(this WebApplication app)
    {
        app.UseWhen(c => c.Features.Get<TransportEntry>()?.Kind == EntryKind.Proxy,
            branch => branch.UseForwardedHeaders());
        app.Use(app.Services.GetRequiredService<RokatIngress>().ProcessAsync);
    }
}
