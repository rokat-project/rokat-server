namespace Rokat.Server.Files;

/// <summary>Marks multipart requests before any form buffering so scheduled cleanup cannot unlink active spool files.</summary>
public sealed class MultipartTemporaryFileMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, HttpRequestTemporaryFiles files)
    {
        if (context.Request.HasFormContentType)
            context.Response.RegisterForDispose(files.EnterRequest());
        await next(context);
    }
}
