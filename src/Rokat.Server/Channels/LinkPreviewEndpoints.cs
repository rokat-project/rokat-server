using Rokat.Application.Channels;

namespace Rokat.Server.Channels;

/// <summary>Serves message-bound public link metadata and sanitized images under current channel permissions.</summary>
public static class LinkPreviewEndpoints
{
    public static void MapLinkPreviewEndpoints(this IEndpointRouteBuilder endpoints)
    {
        const string path = "/api/v1/channels/{channelId:guid}/messages/{messageId:guid}/link-previews";
        endpoints.MapGet(path, ReadAsync);
        endpoints.MapGet(path + "/{index:int}/image", ReadImageAsync);
    }

    private static async Task<IResult> ReadAsync(HttpContext context, Guid channelId, Guid messageId,
        MessageLinkPreviewService service, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(await service.ReadAsync(TextChannelEndpoints.UserId(context), channelId, messageId,
            cancellationToken));
    }

    private static async Task<IResult> ReadImageAsync(HttpContext context, Guid channelId, Guid messageId,
        int index, MessageLinkPreviewService service, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        var bytes = await service.ReadImageAsync(TextChannelEndpoints.UserId(context), channelId, messageId,
            index, context.Request.Query["url"].FirstOrDefault(), cancellationToken);
        return bytes is null ? Results.NotFound() : Results.Bytes(bytes, "image/jpeg");
    }
}
