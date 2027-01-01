namespace Rokat.Server.Security;

/// <summary>Bounds API JSON bodies before Minimal API parameter binding, including chunked vendor JSON.</summary>
public sealed class JsonBodySizeMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        var path = RokatRouteSecurity.Path(context);
        if (!path.StartsWithSegments("/api/v1") || !request.HasJsonContentType())
        {
            await next(context);
            return;
        }

        var maximumBytes = HttpMethods.IsPost(request.Method) &&
                           path.Equals("/api/v1/emojis", StringComparison.OrdinalIgnoreCase)
            ? ServerEmojiLimits.MaximumJsonUploadBytes
            : HttpMethods.IsPut(request.Method) &&
              path.Equals(ProtocolConstants.AdminAppearancePath, StringComparison.OrdinalIgnoreCase)
                ? 12 * 1024 * 1024
                : path.StartsWithSegments("/api/v1/automod")
                    ? 1024 * 1024
                    : HttpMethods.IsPost(request.Method) &&
                      path.Equals("/api/v1/direct-messages/envelopes", StringComparison.OrdinalIgnoreCase)
                        ? 8 * 1024 * 1024
                        : ApiRequestReader.MaximumBodyBytes;
        if (HttpMethods.IsPut(request.Method) &&
            (path.Equals(ProtocolConstants.NetworkProfilePath, StringComparison.OrdinalIgnoreCase) ||
             path.Equals(ProtocolConstants.NetworkContributionPath, StringComparison.OrdinalIgnoreCase)))
        {
            maximumBytes = path.Equals(ProtocolConstants.NetworkProfilePath, StringComparison.OrdinalIgnoreCase)
                ? 46L * 1024 * 1024 : 12L * 1024 * 1024;
            var limit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
            if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = maximumBytes;
        }
        if (request.ContentLength > maximumBytes)
        {
            await ApiProblemResults.InvalidRequest(context).ExecuteAsync(context);
            return;
        }

        var originalBody = request.Body;
        request.Body = ApiRequestReader.LimitBody(originalBody, maximumBytes);
        try
        {
            await next(context);
        }
        finally
        {
            request.Body = originalBody;
        }
    }
}
