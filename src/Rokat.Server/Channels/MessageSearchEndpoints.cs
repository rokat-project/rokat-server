using Rokat.Application.Channels;

namespace Rokat.Server.Channels;

/// <summary>Exposes authenticated server-wide message search without returning unreadable channel content.</summary>
public static class MessageSearchEndpoints
{
    public static void MapMessageSearchEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/messages/search", SearchAsync);
    }

    private static async Task<IResult> SearchAsync(HttpContext context, MessageSearchService service,
        CancellationToken cancellationToken)
    {
        var filter = context.Request.Query["forumId"].FirstOrDefault();
        Guid? forumId = null;
        if (filter is not null)
        {
            if (!Guid.TryParse(filter, out var parsedForumId))
                throw new TextChannelException("InvalidRequest", "The forum search identity is invalid.");
            forumId = parsedForumId;
        }

        var page = await service.SearchAsync(TextChannelEndpoints.UserId(context),
            context.Request.Query["query"].FirstOrDefault(), context.Request.Query["cursor"].FirstOrDefault(), forumId, cancellationToken);
        return Results.Ok(new MessageSearchResponse((MessageSearchHit[])[.. page.Messages.Select(message => new MessageSearchHit(
            message.MessageId, message.ChannelId, message.ChannelName, message.AuthorDisplayName,
            message.Preview, message.CreatedAt, message.ForumId)
        {
            IsArchived = message.IsArchived,
            HasAttachments = message.HasAttachments
        })], page.NextCursor, page.IsComplete));
    }
}
