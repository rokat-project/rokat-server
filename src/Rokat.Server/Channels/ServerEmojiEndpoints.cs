using Rokat.Application.Channels;
using Rokat.Server.Security;

namespace Rokat.Server.Channels;

/// <summary>Serves the local emoji catalogue and authorized image commands through ordinary profile sessions.</summary>
public static class ServerEmojiEndpoints
{
    public static void MapServerEmojiEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/emojis", async (HttpContext context, IServerEmojiStore store, CancellationToken ct) =>
            Results.Ok(await store.ListAsync(TextChannelEndpoints.UserId(context), ct)));
        endpoints.MapPost("/api/v1/emojis", async (HttpContext context, UploadServerEmojiRequest request,
            IServerEmojiStore store, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(context, request.RequestId);
            return Results.Ok(await store.UploadAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context),
                request,
                ct));
        });
        endpoints.MapPatch("/api/v1/emojis/{emojiId:guid}", async (HttpContext context, Guid emojiId,
            RenameServerEmojiRequest request, IServerEmojiStore store, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(context, request.RequestId);
            return Results.Ok(await store.RenameAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context),
                emojiId, request, ct));
        });
        endpoints.MapDelete("/api/v1/emojis/{emojiId:guid}", async (HttpContext context, Guid emojiId,
            [Microsoft.AspNetCore.Mvc.FromBody] DeleteServerEmojiRequest request, IServerEmojiStore store,
            CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(context, request.RequestId);
            return Results.Ok(await store.DeleteAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context),
                emojiId,
                request, ct));
        });
        endpoints.MapGet("/api/v1/emojis/{emojiId:guid}/content", async (HttpContext context, Guid emojiId,
            Guid? channelId,
            IServerEmojiStore store, CancellationToken ct) =>
        {
            var media = await store.ReadAsync(TextChannelEndpoints.UserId(context), emojiId, channelId, ct);
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.File(media.Content, media.ContentType);
        });
    }
}
