using Rokat.Application.Channels;
using Rokat.Server.Security;

namespace Rokat.Server.Channels;

/// <summary>Exposes authenticated personalized polls, current message lookup and bounded message pins.</summary>
public static class ChatFeatureEndpoints
{
    public static void MapChatFeatureEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/channels/{channelId:guid}/messages/{messageId:guid}",
            (HttpContext context, Guid channelId, Guid messageId, IChatFeatureStore store, CancellationToken ct) =>
                Handle(async () =>
                    ToMessage(context,
                        await store.GetMessageAsync(TextChannelEndpoints.UserId(context), channelId, messageId, ct))));
        endpoints.MapPost("/api/v1/channels/{channelId:guid}/polls",
            (HttpContext context, Guid channelId, CreatePollRequest request, IChatFeatureStore store,
                CancellationToken ct) => Handle(async () =>
            {
                if (request.ChannelId != channelId)
                    throw new TextChannelException("MessageInvalid", "The channel identifier is invalid.");
                ApiProblemResults.SetRequestId(context, request.RequestId);
                return new SendMessageResult(ChannelContractMapper.ToContract(
                    await store.CreatePollAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context), request,
                        ct)));
            }));
        endpoints.MapGet("/api/v1/channels/{channelId:guid}/messages/{messageId:guid}/poll",
            (HttpContext context, Guid channelId, Guid messageId, IChatFeatureStore store, CancellationToken ct) =>
                Handle(() =>
                    store.GetPollAsync(TextChannelEndpoints.UserId(context), channelId, messageId, ct)));
        endpoints.MapPut("/api/v1/channels/{channelId:guid}/messages/{messageId:guid}/poll/vote",
            VoteAsync);
        endpoints.MapPost("/api/v1/channels/{channelId:guid}/messages/{messageId:guid}/poll/close",
            (HttpContext context, Guid channelId, Guid messageId, ClosePollRequest request, IChatFeatureStore store,
                CancellationToken ct) => Handle(() =>
            {
                ApiProblemResults.SetRequestId(context, request.RequestId);
                return store.CloseAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context), channelId,
                    messageId, request, ct);
            }));
        endpoints.MapGet(
            "/api/v1/channels/{channelId:guid}/messages/{messageId:guid}/poll/options/{optionId:guid}/voters",
            (HttpContext context, Guid channelId, Guid messageId, Guid optionId, int? offset, int? limit,
                IChatFeatureStore store, CancellationToken ct) => Handle(() =>
                store.GetVotersAsync(TextChannelEndpoints.UserId(context), channelId, messageId, optionId, offset ?? 0,
                    limit ?? 50, ct)));
        endpoints.MapGet("/api/v1/channels/{channelId:guid}/pins",
            (HttpContext context, Guid channelId, IChatFeatureStore store, CancellationToken ct) => Handle(async () =>
                ToContract(await store.GetPinsAsync(TextChannelEndpoints.UserId(context), channelId, ct))));
        endpoints.MapPut("/api/v1/channels/{channelId:guid}/messages/{messageId:guid}/pin",
            (HttpContext context, Guid channelId, Guid messageId, SetMessagePinRequest request, IChatFeatureStore store,
                CancellationToken ct) => Handle(async () =>
            {
                ApiProblemResults.SetRequestId(context, request.RequestId);
                return ToContract(await store.SetPinAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context),
                    channelId, messageId,
                    request, ct));
            }));
    }

    private static MessageDto ToMessage(HttpContext context, TextMessageRecord message)
    {
        if (RokatAccessAuthenticationHandler.RequirePrincipal(context).IsBot && message.Kind != MessageKind.Text)
            throw new TextChannelException("MessageNotFound", "The text message was not found.");
        return ChannelContractMapper.ToContract(message);
    }

    private static PinnedMessagesResponse ToContract(IReadOnlyList<PinnedMessageRecord> pins)
    {
        return new PinnedMessagesResponse((PinnedMessageDto[])[.. pins.Select(x =>
            new PinnedMessageDto(ChannelContractMapper.ToContract(x.Message), x.PinnedByUserId, x.PinnedByDisplayName,
                x.PinnedAt))]);
    }

    private static async Task<IResult> VoteAsync(HttpContext context, Guid channelId, Guid messageId,
        VotePollRequest request, IChatFeatureStore store, CancellationToken ct)
    {
        ApiProblemResults.SetRequestId(context, request.RequestId);
        var user = TextChannelEndpoints.UserId(context);
        try
        {
            return Results.Ok(await store.VoteAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context),
                channelId, messageId, request, ct));
        }
        catch (TextChannelException exception) when (exception.Code == ApiErrorCodes.Conflict)
        {
            // Recheck access and project for this user; a conflict must not reveal hidden results.
            var current = await store.GetPollAsync(user, channelId, messageId, ct);
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "The ballot changed since it was loaded.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = ApiErrorCodes.Conflict,
                    ["requestId"] = ApiProblemResults.GetRequestId(context),
                    ["currentPoll"] = current
                });
        }
    }

    private static async Task<IResult> Handle<T>(Func<Task<T>> operation)
    {
        return Results.Ok(await operation());
    }
}
