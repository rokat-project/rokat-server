using Microsoft.AspNetCore.Authentication;

namespace Rokat.Server.Security;

/// <summary>Shares authenticated HTTP budgets across sessions and isolates expensive resource operations.</summary>
public sealed class ProtectionProfileMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, ApiProtection protection)
    {
        var path = RokatRouteSecurity.Path(context);
        if (!RokatRouteSecurity.IsApplicationRoute(path) || RokatRouteSecurity.IsExemptFromProfileLimits(path))
        {
            await next(context);
            return;
        }

        if (context.User.Identity?.IsAuthenticated != true)
        {
            var result = await context.AuthenticateAsync(RokatRouteSecurity.AuthenticationScheme(path));
            if (result.Succeeded) context.User = result.Principal!;
        }

        if (!Guid.TryParse(context.User.FindFirst(AccessCredentials.UserIdClaim)?.Value, out var userId))
        {
            await next(context);
            return;
        }

        var machine =
            context.Items[typeof(Rokat.Application.Security.SessionPrincipal)] as
                Rokat.Application.Security.SessionPrincipal;
        var installationId = machine?.BotInstallationId;
        var key = installationId?.ToString("D") ?? userId.ToString("D");
        var budget = installationId.HasValue ? "bot" : "profile";
        var category = Category(context.Request, path);
        var (burst, refill) = category switch
        {
            "search" => (40, 4d),
            "preview" => (120, 10d),
            "upload" or "download" => (256, 30d),
            "media" or "write" => (120, 20d),
            _ => (600, 120d)
        };
        if (!protection.TryConsume(budget + ".http", key, 1200, 240) ||
            !protection.TryConsume(budget + "." + category, key, burst, refill))
        {
            await ApiProtection.RejectAsync(context);
            return;
        }

        var (perProfile, total) = category switch
        {
            "search" => (4, 32),
            "preview" or "upload" => (16, 128),
            "download" => (24, 192),
            _ => (64, 512)
        };
        using var permit = protection.TryEnter(budget + ".inflight." + category, key, perProfile, total);
        if (permit is null)
        {
            await ApiProtection.RejectAsync(context);
            return;
        }

        await next(context);
    }

    private static string Category(HttpRequest request, PathString path)
    {
        var value = path.Value ?? string.Empty;
        if (value.EndsWith("/search", StringComparison.OrdinalIgnoreCase)) return "search";
        if (value.Contains("/link-previews", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("/preview", StringComparison.OrdinalIgnoreCase)) return "preview";
        var read = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);
        return read switch
        {
            false when value.Contains("/uploads", StringComparison.OrdinalIgnoreCase) ||
                       value.Contains("/files/tus", StringComparison.OrdinalIgnoreCase) ||
                       request.HasFormContentType => "upload",
            true when value.Contains("/files/", StringComparison.OrdinalIgnoreCase) => "download",
            _ when value.Contains("/media/", StringComparison.OrdinalIgnoreCase) => "media",
            _ => read || HttpMethods.IsOptions(request.Method) ? "read" : "write"
        };
    }
}
