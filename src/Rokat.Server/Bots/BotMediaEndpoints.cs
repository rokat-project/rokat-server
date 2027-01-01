using Microsoft.AspNetCore.Mvc;
using Rokat.Application.Bots;
using Rokat.Application.Media;
using Rokat.Infrastructure.Bots;
using Rokat.Server.Security;

namespace Rokat.Server.Bots;

/// <summary>Exposes only the current machine's audio publishing admission and observable revocation state.</summary>
public static class BotMediaEndpoints
{
    public static void MapBotMediaEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var runtime = endpoints.MapGroup("").WithMetadata(BotRuntimeEndpointAccess.Instance);
        runtime.MapPost("/api/v1/bots/media-sessions", async (HttpContext context,
            EnterMediaSessionRequest request, BotMediaCommandService commands,
            CancellationToken ct) =>
        {
            ApiRequestReader.RequireRequestId(context, request.RequestId);
            var actor = BotRuntimeEndpoints.RequireBot(context);
            var (admission, token) =
                await commands.EnterAsync(actor, request, ct);
            return Results.Ok(Grant(admission, token, actor.AuthorizationGeneration));
        });
        runtime.MapGet("/api/v1/bots/media-sessions/{sessionId:guid}", async (HttpContext context,
            Guid sessionId, IBotAccessStore access, MediaSessionService media, IBotMediaAdmissionGuard guard,
            CancellationToken ct) =>
        {
            var actor = BotRuntimeEndpoints.RequireBot(context);
            await access.RequireRuntimeAsync(actor, ct);
            var status = await media.GetStatusAsync(actor.ToSessionPrincipal(), sessionId, ct);
            var sources = await guard.GetBotReceiveSourcesAsync(actor.UserId, actor.SessionId, sessionId, ct);
            return Results.Ok(new BotMediaSessionStatusDto(new MediaSessionStatusResponse(status.SessionId,
                    status.ChannelId, status.RoomId,
                    status.State.ToString(), status.IsCurrent, status.RevocationReason, status.CanReauthorize,
                    status.MicrophoneBitrateKbps, status.QualityPolicy, status.AuthorizedScreenShareQuality,
                    status.ScreenShareStopReason, status.AfkPlacement, status.MovedToChannelId,
                    status.MovedToChannelName),
                sources, guard.GetBotRevocationState(actor.UserId, actor.SessionId, sessionId)));
        });
        runtime.MapDelete("/api/v1/bots/media-sessions/{sessionId:guid}", async (HttpContext context,
            Guid sessionId, [FromBody] LeaveMediaSessionRequest request, BotMediaCommandService commands,
            CancellationToken ct) =>
        {
            ApiRequestReader.RequireRequestId(context, request.RequestId);
            if (request.SessionId != sessionId) throw new ArgumentException("The session identity differs.");
            var actor = BotRuntimeEndpoints.RequireBot(context);
            await commands.LeaveAsync(actor, sessionId, request, ct);
            return Results.NoContent();
        });
    }

    private static BotMediaSessionGrantDto Grant(MediaSessionAccess access, MediaAccessToken token, long generation)
    {
        return new BotMediaSessionGrantDto(new MediaSessionGrantResponse(access.SessionId, access.ChannelId,
            access.RoomId, access.Identity, access.RoomName,
            token.ServerUrl.ToString(), token.Token, token.ExpiresAt, access.PasswordVersion,
            MediaSourceNames.ToNames(access.Sources), MediaSourceNames.ToNames(access.AllowedSources),
            access.MicrophoneBitrateKbps, access.QualityPolicy, access.AuthorizedScreenShareQuality,
            access.ScreenShareStopReason), MediaSourceNames.ToNames(access.ReceiveSources), generation);
    }
}
