namespace Rokat.Server.Security;

/// <summary>Bounds incoming work before authentication and keeps recently verified profiles separate from anonymous traffic.</summary>
public sealed class ProtectionIngressMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, ApiProtection protection)
    {
        var path = RokatRouteSecurity.Path(context);
        if (path.Equals(ProtocolConstants.NetworkRecoverPath, StringComparison.OrdinalIgnoreCase) &&
            (!protection.TryConsume("network.recover.ip", ApiProtection.ClientKey(context), 8, 0.2d) ||
             !protection.TryConsume("network.recover.global", "server", 64, 8d)))
        {
            await ApiProtection.RejectAsync(context);
            return;
        }
        var bulkNetwork = path.Equals(ProtocolConstants.NetworkProfilePath, StringComparison.OrdinalIgnoreCase) ||
                          path.Equals(ProtocolConstants.NetworkRecoverPath, StringComparison.OrdinalIgnoreCase) ||
                          (path.Equals(ProtocolConstants.NetworkContributionPath, StringComparison.OrdinalIgnoreCase) &&
                           HttpMethods.IsPut(context.Request.Method));
        using var networkPermit = bulkNetwork
            ? protection.TryEnter("network.transfers", ApiProtection.ClientKey(context), 2, 8)
            : null;
        if (bulkNetwork && networkPermit is null)
        {
            await ApiProtection.RejectAsync(context);
            return;
        }
        var category = Category(path);
        var userId = Guid.Empty;
        var sessionId = Guid.Empty;
        var known = category is "general" or "recovery" &&
                    protection.TryGetVerifiedAdmission(AccessCredentials.BearerToken(context.Request), out userId,
                        out sessionId);
        var key = known ? userId.ToString("D") : ApiProtection.ClientKey(context);
        var (burst, refill) = category switch
        {
            "connect" => (120, 2d),
            "refresh" => (600, 20d),
            "recovery" => (120, 10d),
            "webhook" => (1200, 200d),
            _ => (1200, 300d)
        };
        var (globalBurst, globalRefill) = category switch
        {
            "connect" => (300, 20d),
            "refresh" => (2400, 100d),
            "recovery" => (1200, 100d),
            "webhook" => (2400, 400d),
            _ => (6000, 2000d)
        };
        // Admission hints never authorize requests. Durable authentication still runs below for every accepted request.
        if (known)
        {
            var profileBurst = category == "recovery" ? 120 : 600;
            var profileRefill = category == "recovery" ? 10d : 120d;
            if (!protection.TryConsume("profile.ingress." + category, key, profileBurst, profileRefill) ||
                !protection.TryConsume("session.ingress." + category, sessionId.ToString("D"), profileBurst,
                    profileRefill))
            {
                await ApiProtection.RejectAsync(context);
                return;
            }
        }
        else if (!protection.TryConsume("http.ip." + category, key, burst, refill))
        {
            await ApiProtection.RejectAsync(context);
            return;
        }

        var hub = path.StartsWithSegments(ProtocolConstants.AppHubPath) ||
                  path.StartsWithSegments("/hubs/v1/bots");
        var mediaSocket = RokatRouteSecurity.IsMediaSocketRequest(context);
        var lifetimeCategory = category is "refresh" or "recovery" or "webhook" ? category : "general";
        var identityPolicy = hub
            ? known ? "http.known.hub-handshake" : "http.hub-handshake"
            : (known ? "http.known.inflight." : "http.inflight.") + lifetimeCategory;
        using var identityPermit = mediaSocket
            ? null
            : protection.TryEnter(identityPolicy, key,
                known ? hub ? 8 : 16 : 32, known ? hub ? 256 : 512 : 128);
        if ((!mediaSocket && identityPermit is null) ||
            !protection.TryConsume("http.global." + category, "server", globalBurst, globalRefill))
        {
            await ApiProtection.RejectAsync(context);
            return;
        }

        // Media sockets hold their own authorization and connection permits in the gateway.
        if (mediaSocket)
        {
            await next(context);
            return;
        }

        var serverLimit = hub ? 256 : lifetimeCategory == "general" ? 512 : 128;
        using var serverPermit =
            protection.TryEnter(hub ? "http.server.hub-handshake" : "http.server.inflight." + lifetimeCategory,
                "server", serverLimit, serverLimit);
        if (serverPermit is null)
        {
            await ApiProtection.RejectAsync(context);
            return;
        }

        // Release both startup permits on response headers instead of retaining WS/SSE/long polling capacity.
        if (hub)
            context.Response.OnStarting(static state =>
            {
                var permits = ((IDisposable Identity, IDisposable Server))state;
                permits.Identity.Dispose();
                permits.Server.Dispose();
                return Task.CompletedTask;
            }, (identityPermit!, serverPermit));
        await next(context);
    }

    private static string Category(PathString path)
    {
        if (path.Equals(ProtocolConstants.ConnectPath, StringComparison.OrdinalIgnoreCase)) return "connect";
        if (path.Equals(ProtocolConstants.CancelConnectionPath, StringComparison.OrdinalIgnoreCase) ||
            path.Equals(ProtocolConstants.LogoutPath, StringComparison.OrdinalIgnoreCase)) return "recovery";
        return "general";
    }
}
