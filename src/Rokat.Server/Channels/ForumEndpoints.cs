using Rokat.Application.Channels;
using Rokat.Server.Security;

namespace Rokat.Server.Channels;

/// <summary>Exposes forum settings, topic discovery and authorized lifecycle commands through the normal profile session.</summary>
public static class ForumEndpoints
{
    public static void MapForumEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/v1/channels/{forumId:guid}/forum",
            (HttpContext context, Guid forumId, ForumService service, CancellationToken ct) =>
                Read(async () => await service.GetSettingsAsync(TextChannelEndpoints.UserId(context), forumId, ct)));
        routes.MapPut("/api/v1/channels/{forumId:guid}/forum", (HttpContext context, Guid forumId,
                UpdateForumSettingsRequest request, ForumService service, CancellationToken ct) =>
            Read(async () =>
            {
                ApiProblemResults.SetRequestId(context, request.RequestId);
                return await service.UpdateSettingsAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context),
                    forumId, request, ct);
            }));
        routes.MapGet("/api/v1/channels/{forumId:guid}/posts", (HttpContext context, Guid forumId, ForumSortOrder? sort,
                string? query, bool? archived, string? cursor, int? limit, string? tag,
                ForumSortDirection? direction, ForumService service,
                CancellationToken ct) =>
            Read(async () => await service.ListAsync(TextChannelEndpoints.UserId(context), forumId, sort, query,
                archived, cursor, limit ?? 30, tag, direction ?? ForumSortDirection.Descending, ct)));
        routes.MapPost("/api/v1/channels/{forumId:guid}/posts", (HttpContext context, Guid forumId,
                CreateForumPostRequest request, ForumService service, CancellationToken ct) =>
            Read(async () =>
            {
                ApiProblemResults.SetRequestId(context, request.RequestId);
                return await service.CreateAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context), forumId,
                    request, ct);
            }));
        routes.MapGet("/api/v1/forum-posts/{postId:guid}",
            (HttpContext context, Guid postId, ForumService service, CancellationToken ct) =>
                Read(async () => await service.GetAsync(TextChannelEndpoints.UserId(context), postId, ct)));
        routes.MapPut("/api/v1/forum-posts/{postId:guid}", (HttpContext context, Guid postId,
                UpdateForumPostRequest request, ForumService service, CancellationToken ct) =>
            Read(async () =>
            {
                ApiProblemResults.SetRequestId(context, request.RequestId);
                return await service.UpdateAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context), postId,
                    request, ct);
            }));
        routes.MapPost("/api/v1/forum-posts/{postId:guid}/state", (HttpContext context, Guid postId,
                ChangeForumPostStateRequest request, ForumService service, CancellationToken ct) =>
            Read(async () =>
            {
                ApiProblemResults.SetRequestId(context, request.RequestId);
                return await service.ChangeStateAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context),
                    postId, request, ct);
            }));
        routes.MapDelete("/api/v1/forum-posts/{postId:guid}", (HttpContext context, Guid postId,
                [Microsoft.AspNetCore.Mvc.FromBody] DeleteForumPostRequest request, ForumService service,
                CancellationToken ct) =>
            Delete(async () =>
            {
                ApiProblemResults.SetRequestId(context, request.RequestId);
                await service.DeleteAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context), postId, request,
                    ct);
            }));
        routes.MapDelete("/api/v1/channels/{forumId:guid}/forum", (HttpContext context, Guid forumId,
                [Microsoft.AspNetCore.Mvc.FromBody] DeleteForumRequest request, ForumService service,
                CancellationToken ct) =>
            Delete(async () =>
            {
                ApiProblemResults.SetRequestId(context, request.RequestId);
                await service.DeleteForumAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context), forumId,
                    request, ct);
            }));
    }

    private static async Task<IResult> Read<T>(Func<Task<T>> action)
    {
        return Results.Ok(await action());
    }

    private static async Task<IResult> Delete(Func<Task> action)
    {
        await action();
        return Results.NoContent();
    }
}
