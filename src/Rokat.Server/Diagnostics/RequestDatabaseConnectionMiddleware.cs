using Rokat.Application.Persistence;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Server.Diagnostics;

/// <summary>Shares one pooled MariaDB connection for finite HTTP requests and releases it before response streaming.</summary>
public sealed class RequestDatabaseConnectionMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, IDatabaseProviderAdapter provider)
    {
        if (provider.Provider != DatabaseProvider.MariaDb || !IsFiniteApiRequest(context))
        {
            await next(context);
            return;
        }

        var database = context.RequestServices.GetRequiredService<RokatDbContext>();
        await using var connection = await DatabaseConnectionLease.OpenAsync(database, context.RequestAborted);
        await next(context);
    }

    private static bool IsFiniteApiRequest(HttpContext context)
    {
        if (context.GetEndpoint() is not RouteEndpoint endpoint || endpoint.RoutePattern.RawText is not { } route
                                                                || !route.StartsWith("/api/v1/",
                                                                    StringComparison.OrdinalIgnoreCase)) return false;
        if (route is ProtocolConstants.ServerPingPath) return false;
        if (route.StartsWith("/api/v1/files/tus", StringComparison.OrdinalIgnoreCase) ||
            context.Request.HasFormContentType) return false;
        return route is not (ProtocolConstants.UserAvatarPath or ProtocolConstants.UserBannerPath or
                   ProtocolConstants.FileAttachmentDownloadPath or ProtocolConstants.FileAttachmentPreviewPath or
                   ProtocolConstants.FileCatalogPreviewPath or
                   ProtocolConstants.FileCatalogContentPath or ProtocolConstants.FileAttachmentContentPath) &&
               route != ProtocolConstants.FileCatalogItemPath + "/download";
    }
}
