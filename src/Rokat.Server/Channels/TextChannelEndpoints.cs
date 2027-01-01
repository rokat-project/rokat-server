using Rokat.Application.Channels;
using Rokat.Application.Moderation;
using Rokat.Application.Operations;
using Rokat.Application.Security;
using Rokat.Server.Security;
using static Rokat.Server.Channels.ChannelContractMapper;

namespace Rokat.Server.Channels;

/// <summary>Maps channel bootstrap, message history, message mutations and reaction requests to HTTP.</summary>
public static class TextChannelEndpoints
{
    public static void MapTextChannelEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapChatFeatureEndpoints();
        endpoints.MapMessageSearchEndpoints();
        endpoints.MapChannelManagementEndpoints();
        endpoints.MapRoleEndpoints();
        endpoints.MapGet(ProtocolConstants.BootstrapPath, BootstrapAsync)
            .AddEndpointFilter<Diagnostics.BootstrapReadSnapshotFilter>();
        endpoints.MapGet("/api/v1/channels/{channelId:guid}/messages", HistoryAsync);
        endpoints.MapGet("/api/v1/channels/{channelId:guid}/events", EventsAsync);
        endpoints.MapPost("/api/v1/channels/{channelId:guid}/messages", SendAsync);
        endpoints.MapPut("/api/v1/channels/{channelId:guid}/messages/{messageId:guid}", EditAsync);
        endpoints.MapDelete("/api/v1/channels/{channelId:guid}/messages/{messageId:guid}", DeleteAsync);
        endpoints.MapPost("/api/v1/channels/{channelId:guid}/messages/{messageId:guid}/reactions", AddReactionAsync);
        endpoints.MapDelete("/api/v1/channels/{channelId:guid}/messages/{messageId:guid}/reactions",
            RemoveReactionAsync);
    }

    private static async Task<IResult> BootstrapAsync(
        HttpContext context, TextChannelService service, ServerInfoService infoService, IProfileStore profiles,
        IAutoModStore autoMod,
        Application.Media.IServerMediaQualityStore mediaQuality,
        Application.Media.MediaOptions media,
        CancellationToken cancellationToken)
    {
        var userId = UserId(context);
        var bootstrap = await service.GetBootstrapAsync(userId, cancellationToken);
        var info = await infoService.GetAsync(cancellationToken);
        var principal = context.Items[typeof(SessionPrincipal)] as SessionPrincipal ??
                        throw new SessionExpiredException();
        var profile = await profiles.ReadAsync(principal, cancellationToken);
        var quality = await mediaQuality.ReadAsync(cancellationToken);
        var visible = bootstrap.Channels.Select(channel =>
        {
            var summary = ToContract(channel);
            var voice = channel.Type == TextChannelKind.Voice;
            int? effective = voice
                ? MediaQualityPolicy.EffectiveMicrophoneBitrate(
                    channel.MicrophoneBitrateKbps, quality.MaximumMicrophoneBitrateKbps)
                : null;
            return summary with
            {
                Settings = new ChannelSettingsDto(channel.Id, channel.Version, summary.Type,
                    summary.IsArchived, (ChannelPermission)channel.CommonDeniedPermissions,
                    voice ? channel.MaxParticipants : null, voice ? channel.MicrophoneBitrateKbps : null,
                    effective, voice && effective != channel.MicrophoneBitrateKbps)
            };
        }).ToArray();
        return Results.Ok(new BootstrapResponse(info.InstanceId, userId, visible, bootstrap.ScopeWatermarks,
            await autoMod.ReadSettingsAsync(cancellationToken), (ChannelPermission)bootstrap.ServerPermissions,
            bootstrap.StartTextChannelId,
            info.Appearance is { } appearance
                ? new ServerAppearanceDto(appearance.Version, appearance.LightAccentColor,
                    appearance.DarkAccentColor,
                    appearance.Description, appearance.Rules, PublicServerInfo.BannerUrl(appearance),
                    appearance.BannerCrop, PublicServerInfo.CoverUrl(appearance), appearance.CoverCrop,
                    appearance.CoverColor)
                : null,
            new ProfileDto(profile.UserId, profile.DisplayName, profile.AvatarVersion, profile.HasAvatar,
                profile.IsOnline),
            PublicServerInfo.Create(info, media.Enabled),
            bootstrap.EveryoneServerPermissions is { } everyoneServerPermissions
                ? (ChannelPermission)(long)everyoneServerPermissions
                : null));
    }

    private static async Task<IResult> EventsAsync(
        HttpContext context, Guid channelId, TextChannelService service, CancellationToken cancellationToken)
    {
        var after = ParseAfter(context.Request.Query["after"].FirstOrDefault());
        var limit = ParseReplayLimit(context.Request.Query["limit"].FirstOrDefault());
        var userId = UserId(context);
        var page = await service.GetEventsAsync(userId, channelId, after, limit, cancellationToken);
        return Results.Ok(ToContract(page, userId));
    }

    private static async Task<IResult> HistoryAsync(
        HttpContext context, Guid channelId, TextChannelService service, CancellationToken cancellationToken)
    {
        var hasAfter = context.Request.Query.ContainsKey("after");
        if (hasAfter && context.Request.Query.ContainsKey("before"))
            throw new TextChannelException(ApiErrorCodes.MessageInvalid,
                "Only one history cursor direction is allowed.");
        var before = ParseCursor(context.Request.Query["before"].FirstOrDefault());
        var limit = ParseLimit(context.Request.Query["limit"].FirstOrDefault());
        var afterValue = context.Request.Query["after"].FirstOrDefault();
        long after = 0;
        if (hasAfter && (!long.TryParse(afterValue, out after) || after < 0))
            throw new TextChannelException(ApiErrorCodes.MessageInvalid, "The history cursor is invalid.");
        var page = hasAfter
            ? await service.GetNewerHistoryAsync(UserId(context), channelId, after, limit, cancellationToken)
            : await service.GetHistoryAsync(UserId(context), channelId, before, limit, cancellationToken);
        return Results.Ok(new HistoryResponse((MessageDto[])[.. page.Messages.Select(ToContract)], page.HasMore,
            page.NextBefore,
            page.CurrentSequence, page.NextAfter));
    }

    private static async Task<IResult> SendAsync(
        HttpContext context, Guid channelId, TextChannelService service, CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<SendMessageRequest>(cancellationToken)
                      ?? throw new TextChannelException(ApiErrorCodes.MessageInvalid,
                          "The message request is required.");
        if (request.RequestId == Guid.Empty || request.ClientMessageId == Guid.Empty ||
            request.ChannelId != channelId)
            throw new TextChannelException(ApiErrorCodes.MessageInvalid, "The message request is invalid.");
        ApiProblemResults.SetRequestId(context, request.RequestId);
        var result = await service.SendMessageAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context),
            channelId, request.ClientMessageId,
            request.Content,
            request.AttachmentIds, request.ReplyToMessageId,
            request.Voice?.DurationMilliseconds, cancellationToken);
        var message = ToContract(result.Message);
        return Results.Ok(new SendMessageResult(message));
    }

    private static async Task<IResult> EditAsync(HttpContext context, Guid channelId, Guid messageId,
        TextChannelService service, CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<EditMessageRequest>(cancellationToken)
                      ?? throw new TextChannelException(ApiErrorCodes.MessageInvalid,
                          "The edit request is required.");
        if (request.RequestId == Guid.Empty || request.ChannelId != channelId || request.MessageId != messageId)
            throw new TextChannelException(ApiErrorCodes.MessageInvalid, "The edit request is invalid.");
        ApiProblemResults.SetRequestId(context, request.RequestId);
        var result = await service.EditMessageAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context),
            request.RequestId, channelId, messageId,
            request.ExpectedVersion, request.Content, request.RemovedAttachmentIds, cancellationToken);
        return Results.Ok(new EditMessageResult(ToContract(result.Message)));
    }

    private static async Task<IResult> DeleteAsync(HttpContext context, Guid channelId, Guid messageId,
        TextChannelService service, CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<DeleteMessageRequest>(cancellationToken)
                      ?? throw new TextChannelException(ApiErrorCodes.MessageInvalid,
                          "The delete request is required.");
        if (request.RequestId == Guid.Empty || request.ChannelId != channelId || request.MessageId != messageId)
            throw new TextChannelException(ApiErrorCodes.MessageInvalid, "The delete request is invalid.");
        ApiProblemResults.SetRequestId(context, request.RequestId);
        var result = await service.DeleteMessageAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context),
            request.RequestId, channelId, messageId,
            request.ExpectedVersion, request.Moderator, cancellationToken);
        return Results.Ok(new DeleteMessageResult(ToContract(result.Message)));
    }

    private static Task<IResult> AddReactionAsync(HttpContext context, Guid channelId, Guid messageId,
        TextReactionService service, CancellationToken cancellationToken)
    {
        return ChangeReactionAsync(context, channelId, messageId, service, add: true, cancellationToken);
    }

    private static Task<IResult> RemoveReactionAsync(HttpContext context, Guid channelId, Guid messageId,
        TextReactionService service, CancellationToken cancellationToken)
    {
        return ChangeReactionAsync(context, channelId, messageId, service, add: false, cancellationToken);
    }

    private static async Task<IResult> ChangeReactionAsync(HttpContext context, Guid channelId, Guid messageId,
        TextReactionService service, bool add, CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<ReactionRequest>(cancellationToken)
                      ?? throw new TextChannelException(ApiErrorCodes.InvalidRequest,
                          "The reaction request is required.");
        if (request.RequestId == Guid.Empty || channelId == Guid.Empty || messageId == Guid.Empty)
            throw new TextChannelException(ApiErrorCodes.InvalidRequest, "The reaction request is invalid.");
        ApiProblemResults.SetRequestId(context, request.RequestId);
        var actor = RokatAccessAuthenticationHandler.RequirePrincipal(context);
        var result = await (add
            ? service.AddAsync(actor, request.RequestId, channelId, messageId, request.Emoji,
                request.ExpectedMessageVersion, cancellationToken)
            : service.RemoveAsync(actor, request.RequestId, channelId, messageId, request.Emoji,
                request.ExpectedMessageVersion, cancellationToken));
        return Results.Ok(ToContract(result));
    }

    internal static Guid UserId(HttpContext context)
    {
        return context.Items.TryGetValue(typeof(SessionPrincipal), out var value) && value is SessionPrincipal principal
            ? principal.UserId
            : throw new TextChannelException(ApiErrorCodes.Forbidden, "An authenticated user is required.");
    }

    private static long? ParseCursor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return long.TryParse(value, out var parsed) && parsed > 0
            ? parsed
            : throw new TextChannelException(ApiErrorCodes.MessageInvalid, "The history cursor is invalid.");
    }

    private static long ParseAfter(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        return long.TryParse(value, out var parsed) && parsed >= 0
            ? parsed
            : throw new TextChannelException(ApiErrorCodes.MessageInvalid, "The event cursor is invalid.");
    }

    private static int ParseLimit(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return TextChannelService.DefaultHistoryLimit;
        return int.TryParse(value, out var parsed) && parsed > 0
            ? Math.Min(parsed, TextChannelService.MaximumHistoryLimit)
            : throw new TextChannelException(ApiErrorCodes.MessageInvalid, "The history limit is invalid.");
    }

    private static int ParseReplayLimit(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return TextChannelService.DefaultReplayLimit;
        return int.TryParse(value, out var parsed) && parsed > 0
            ? Math.Min(parsed, TextChannelService.MaximumReplayLimit)
            : throw new TextChannelException(ApiErrorCodes.MessageInvalid, "The event limit is invalid.");
    }
}
