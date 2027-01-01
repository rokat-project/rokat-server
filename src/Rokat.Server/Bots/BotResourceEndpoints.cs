using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Contracts;
using Rokat.Infrastructure.Bots;
using Rokat.Server.Channels;
using Rokat.Server.Security;
using static Rokat.Server.Bots.BotRuntimeEndpoints;

namespace Rokat.Server.Bots;

/// <summary>Maps the closed machine resource surface and delegates each operation through its explicit current grant.</summary>
public static class BotResourceEndpoints
{
    public static void MapBotResourceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var runtime = endpoints.MapGroup("").WithMetadata(BotRuntimeEndpointAccess.Instance);
        var routes = runtime.MapGroup("/api/v1/bots/resources");
        routes.MapGet("/channels",
            async (HttpContext c, EfBotResourceService s, CancellationToken ct) =>
                Results.Ok(await s.ChannelsAsync(RequireBot(c), ct)));
        routes.MapPost("/channels",
            async (HttpContext c, BotChannelCreateRequest r, EfBotResourceService s, CancellationToken ct) =>
            {
                ApiProblemResults.SetRequestId(c, r.RequestId);
                return Results.Ok(await s.CreateChannelAsync(RequireBot(c), r, ct));
            });
        routes.MapPut("/channels/{id:guid}",
            async (HttpContext c, Guid id, BotChannelEditRequest r, EfBotResourceService s, CancellationToken ct) =>
            {
                ApiProblemResults.SetRequestId(c, r.RequestId);
                return Results.Ok(await s.EditChannelAsync(RequireBot(c), id, r, ct));
            });
        routes.MapDelete("/channels/{id:guid}", async (HttpContext c, Guid id, [FromBody] BotResourceMutationRequest r,
            EfBotResourceService s, ForumService forums, IMediaSessionStore media, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(c, r.RequestId);
            await s.DeleteChannelAsync(RequireBot(c), id, r, forums, media, ct);
            return Results.NoContent();
        });
        routes.MapPost("/channels/{id:guid}/archive", async (HttpContext c, Guid id, BotChannelArchiveRequest r,
            EfBotResourceService s, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(c, r.RequestId);
            return Results.Ok(await s.ArchiveChannelAsync(RequireBot(c), id, r, ct));
        });
        routes.MapPut("/channels/{id:guid}/settings", async (HttpContext c, Guid id, BotChannelSettingsRequest r,
            EfBotResourceService s, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(c, r.RequestId);
            return Results.Ok(await s.SetChannelSettingsAsync(RequireBot(c), id, r, ct));
        });
        routes.MapPut("/channels/{id:guid}/overwrites", async (HttpContext c, Guid id, BotChannelOverwriteRequest r,
            EfBotResourceService s, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(c, r.RequestId);
            return Results.Ok(await s.SetOverwriteAsync(RequireBot(c), id, r, ct));
        });
        routes.MapGet("/roles",
            async (HttpContext c, EfBotResourceService s, CancellationToken ct) =>
                Results.Ok(await s.RolesAsync(RequireBot(c), ct)));
        routes.MapPost("/role-assignments",
            async (HttpContext c, BotRoleAssignmentRequest r, EfBotResourceService s, CancellationToken ct) =>
            {
                ApiProblemResults.SetRequestId(c, r.RequestId);
                return Results.Ok(await s.AssignRoleAsync(RequireBot(c), r, ct));
            });
        routes.MapGet("/members",
            async (HttpContext c, string? cursor, int? limit, EfBotResourceService s, CancellationToken ct) =>
                Results.Ok(await s.MembersAsync(RequireBot(c), cursor, limit ?? 50, ct)));
        routes.MapGet("/members/{id:guid}", async (HttpContext c, Guid id, EfBotResourceService s,
            Infrastructure.Persistence.RokatDbContext db, CancellationToken ct) =>
        {
            await s.AuthorizeAsync(RequireBot(c), "members.read", null, null, ct);
            return Results.Ok(await BotResourceReads.MemberAsync(db, id, ct));
        });
        routes.MapGet("/members/{id:guid}/timeout", async (HttpContext c, Guid id, EfBotResourceService s,
            Infrastructure.Persistence.RokatDbContext db, CancellationToken ct) =>
        {
            var actor = RequireBot(c);
            await s.AuthorizeAsync(actor, "members.timeout", null, null, ct);
            var protection = new Rokat.Infrastructure.Channels.AdministrationProtection(db);
            await protection.RequireServerPermissionAsync(actor.UserId,
                Domain.Channels.ChannelPermission.ModerateMembers, ct);
            await protection.RequireAsync(actor.UserId, id, ct: ct);
            var timeout = await db.MemberTimeouts.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == id, ct);
            return Results.Ok(new BotMemberTimeoutDto(id,
                timeout?.IsActive(DateTimeOffset.UtcNow) == true ? timeout.ExpiresAt : null, timeout?.Version ?? 0));
        });
        routes.MapPost("/members/{id:guid}/moderation", async (HttpContext c, Guid id, BotMemberModerationRequest r,
            EfBotResourceService s, IFingerprintProtection fp, IRealtimeConnectionRegistry realtime,
            IMediaSessionStore media, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(c, r.RequestId);
            return Results.Ok(await s.ModerateAsync(RequireBot(c), id, r, fp, realtime, media, ct));
        });
        routes.MapPost("/members/{id:guid}/voice/move", async (HttpContext c, Guid id, MoveMemberVoiceRequest r,
            EfBotResourceService s, IMemberVoiceMover mover, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(c, r.RequestId);
            var actor = RequireBot(c);
            await s.AuthorizeAsync(actor, "members.moderate", r.SourceChannelId, "members.move", ct);
            await s.AuthorizeAsync(actor, "members.moderate", r.DestinationChannelId, "members.move", ct);
            await mover.MoveAsync(actor.ToSessionPrincipal(), null, id, r, ct);
            return Results.NoContent();
        });
        routes.MapPost("/members/{id:guid}/voice/microphone", async (HttpContext c, Guid id, MemberMicrophoneRequest r,
            EfBotResourceService s, IVoiceModerationStore voice, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(c, r.RequestId);
            var actor = RequireBot(c);
            await s.AuthorizeAsync(actor, "members.moderate", r.ChannelId, r.Muted ? "members.mute" : "members.unmute",
                ct);
            await voice.SetMemberMicrophoneAsync(actor.ToSessionPrincipal(), null, id, r, ct);
            return Results.NoContent();
        });
        routes.MapPost("/channels/{channelId:guid}/polls", async (HttpContext c, Guid channelId, CreatePollRequest r,
            EfBotResourceService s, IChatFeatureStore chat, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(c, r.RequestId);
            var actor = RequireBot(c);
            if (channelId != r.ChannelId)
                throw new TextChannelException("InvalidRequest", "The poll channel is invalid.");
            await s.AuthorizeAsync(actor, "polls.create", channelId, "polls.create", ct);
            return Results.Ok(new SendMessageResult(
                ChannelContractMapper.ToContract(await chat.CreatePollAsync(actor.ToSessionPrincipal(), r, ct))));
        });
        routes.MapGet("/channels/{channelId:guid}/messages/{messageId:guid}/poll", async (HttpContext c, Guid channelId,
            Guid messageId, EfBotResourceService s, IChatFeatureStore chat, CancellationToken ct) =>
        {
            var actor = RequireBot(c);
            await s.AuthorizeAsync(actor, "messages.read", channelId, null, ct);
            return Results.Ok(await chat.GetPollAsync(actor.UserId, channelId, messageId, ct));
        });
        routes.MapPost("/channels/{channelId:guid}/messages/{messageId:guid}/poll/close", async (HttpContext c,
            Guid channelId, Guid messageId, ClosePollRequest r, EfBotResourceService s, IChatFeatureStore chat,
            CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(c, r.RequestId);
            var actor = RequireBot(c);
            var db = c.RequestServices.GetRequiredService<Infrastructure.Persistence.RokatDbContext>();
            var ownPoll = await db.Messages.AsNoTracking()
                .AnyAsync(x => x.Id == messageId && x.ChannelId == channelId && x.AuthorId == actor.UserId, ct);
            await s.AuthorizeAsync(actor, ownPoll ? "polls.create" : "polls.manage", channelId, "polls.close", ct);
            return Results.Ok(await chat.CloseAsync(actor.ToSessionPrincipal(), channelId, messageId, r, ct));
        });
        routes.MapGet("/channels/{channelId:guid}/pins", async (HttpContext c, Guid channelId,
            EfBotResourceService s, IChatFeatureStore chat, CancellationToken ct) =>
        {
            var actor = RequireBot(c);
            await s.AuthorizeAsync(actor, "pins.manage", channelId, null, ct);
            return Results.Ok(new PinnedMessagesResponse((PinnedMessageDto[])[.. (await chat.GetPinsAsync(actor.UserId, channelId, ct))
                .Select(x => new PinnedMessageDto(ChannelContractMapper.ToContract(x.Message), x.PinnedByUserId,
                    x.PinnedByDisplayName, x.PinnedAt))]));
        });
        routes.MapPut("/channels/{channelId:guid}/messages/{messageId:guid}/pin", async (HttpContext c, Guid channelId,
            Guid messageId, SetMessagePinRequest r, EfBotResourceService s, IChatFeatureStore chat,
            CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(c, r.RequestId);
            var actor = RequireBot(c);
            await s.AuthorizeAsync(actor, "pins.manage", channelId, r.IsPinned ? "pins.set" : "pins.unset", ct);
            return Results.Ok(new PinnedMessagesResponse(
                (PinnedMessageDto[])[.. (await chat.SetPinAsync(actor.ToSessionPrincipal(), channelId, messageId, r, ct)).Select(x =>
                    new PinnedMessageDto(ChannelContractMapper.ToContract(x.Message), x.PinnedByUserId,
                        x.PinnedByDisplayName, x.PinnedAt))]));
        });
        routes.MapGet("/channels/{id:guid}/voice", async (HttpContext c, Guid id, EfBotResourceService resources,
            IVoiceModerationStore voice, CancellationToken ct) =>
        {
            var actor = RequireBot(c);
            await resources.AuthorizeAsync(actor, "voice.read", id, null, ct);
            var state = await voice.GetStateAsync(actor.ToSessionPrincipal(), null, id, ct);
            return Results.Ok(new BotVoiceChannelDto(id, (BotVoiceParticipantDto[])[.. state.Participants.Select(x => new BotVoiceParticipantDto(
                x.UserId, x.DisplayName, x.MicState,
                state.Restrictions.Any(r =>
                    r.UserId == x.UserId && (r.DeniedSources & Domain.Media.MediaPublishSources.Microphone) != 0),
                x.IsDeafened, x.IsBot))]));
        });
        MapForums(routes);
        routes.MapBotTypingEndpoint();
        endpoints.MapBotResourceFileEndpoints();
    }

    private static void MapForums(RouteGroupBuilder routes)
    {
        routes.MapGet("/forums/{forumId:guid}/posts", async (HttpContext c, Guid forumId, string? cursor, int? limit,
            string? query,
            bool? archived, string? tag, ForumSortOrder? sort, EfBotResourceService s, ForumService forums,
            CancellationToken ct) =>
        {
            var actor = RequireBot(c);
            await s.AuthorizeAsync(actor, "messages.read", forumId, null, ct);
            return Results.Ok(await forums.ListAsync(actor.UserId, forumId, sort, query, archived, cursor,
                limit ?? 30, tag, ct: ct));
        });
        routes.MapGet("/posts/{postId:guid}/replies", async (HttpContext c, Guid postId, long? before, int? limit,
            EfBotResourceService s, TextChannelService text, CancellationToken ct) =>
        {
            var actor = RequireBot(c);
            await s.AuthorizeAsync(actor, "messages.read", postId, null, ct);
            var page = await text.GetHistoryAsync(actor.UserId, postId, before, limit ?? 30, ct);
            return Results.Ok(new HistoryResponse((MessageDto[])[.. page.Messages.Select(ChannelContractMapper.ToContract)],
                page.HasMore, page.NextBefore, page.CurrentSequence, page.NextAfter));
        });
        routes.MapPost("/posts/{postId:guid}/replies", async (HttpContext c, Guid postId, SendMessageRequest r,
            EfBotResourceService s, TextChannelService text, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(c, r.RequestId);
            var actor = RequireBot(c);
            if (r.ChannelId != postId || r.Voice is not null)
                throw new TextChannelException("InvalidRequest", "The reply target is invalid.");
            await s.AuthorizeAsync(actor, "messages.send", postId, "forums.reply", ct);
            var sent = await text.SendMessageAsync(actor.ToSessionPrincipal(), postId, r.ClientMessageId, r.Content,
                r.AttachmentIds, r.ReplyToMessageId, cancellationToken: ct);
            return Results.Ok(new SendMessageResult(ChannelContractMapper.ToContract(sent.Message)));
        });
        routes.MapPut("/posts/{postId:guid}/replies/{messageId:guid}", async (HttpContext c, Guid postId,
            Guid messageId, EditMessageRequest r,
            EfBotResourceService s, TextChannelService text, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(c, r.RequestId);
            var actor = RequireBot(c);
            if (r.ChannelId != postId || r.MessageId != messageId)
                throw new TextChannelException("InvalidRequest", "The reply target is invalid.");
            await s.AuthorizeAsync(actor, "messages.send", postId, "forums.edit", ct);
            var edited = await text.EditMessageAsync(actor.ToSessionPrincipal(), r.RequestId, postId, messageId,
                r.ExpectedVersion, r.Content, r.RemovedAttachmentIds, ct);
            return Results.Ok(new EditMessageResult(ChannelContractMapper.ToContract(edited.Message)));
        });
        routes.MapDelete("/posts/{postId:guid}/replies/{messageId:guid}", async (HttpContext c, Guid postId,
            Guid messageId, [FromBody] DeleteMessageRequest r,
            EfBotResourceService s, TextChannelService text, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(c, r.RequestId);
            var actor = RequireBot(c);
            if (r.ChannelId != postId || r.MessageId != messageId)
                throw new TextChannelException("InvalidRequest", "The reply target is invalid.");
            await s.AuthorizeAsync(actor, r.Moderator ? "messages.moderate" : "messages.send", postId, "forums.delete",
                ct);
            var deleted = await text.DeleteMessageAsync(actor.ToSessionPrincipal(), r.RequestId, postId, messageId,
                r.ExpectedVersion, r.Moderator, ct);
            return Results.Ok(new DeleteMessageResult(ChannelContractMapper.ToContract(deleted.Message)));
        });
    }
}
