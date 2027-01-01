using Rokat.Application.Media;
using Rokat.Server.Security;

namespace Rokat.Server.Channels;

/// <summary>Exposes authenticated media admission and profile-isolated leave/status operations for voice channels.</summary>
public static class MediaSessionEndpoints
{
    public static void MapMediaSessionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/channels/temporary",
            async (HttpContext c, MediaSessionService s, CancellationToken ct) =>
            {
                var request = await c.Request.ReadFromJsonAsync<CreateTemporaryRoomRequest>(ct)
                              ?? throw new ArgumentException("A request is required.");
                ApiProblemResults.SetRequestId(c, request.RequestId);
                var principal = RokatAccessAuthenticationHandler.RequirePrincipal(c);
                var (channel, access, token) = request.ExpectedExistingSessionId is { } expected
                    ? await s.CreateTemporaryWithTransferAsync(principal, request.RequestId, request.Name, expected, ct)
                    : await s.CreateTemporaryAsync(principal, request.RequestId, request.Name, ct);
                return Results.Ok(new CreateTemporaryRoomResponse(ChannelContractMapper.ToManagedContract(channel),
                    Grant(access, token)));
            });
        endpoints.MapDelete("/api/v1/channels/{channelId:guid}/temporary",
            async (HttpContext c, Guid channelId, MediaSessionService s, CancellationToken ct) =>
            {
                var request = await c.Request.ReadFromJsonAsync<DeleteTemporaryRoomRequest>(ct)
                              ?? throw new ArgumentException("A request is required.");
                if (request.RequestId == Guid.Empty) throw new ArgumentException("A request identity is required.");
                ApiProblemResults.SetRequestId(c, request.RequestId);
                await s.DeleteTemporaryAsync(RokatAccessAuthenticationHandler.RequirePrincipal(c), channelId);
                return Results.NoContent();
            });
        endpoints.MapPost("/api/v1/channels/{channelId:guid}/media-session",
            async (HttpContext c, Guid channelId, MediaSessionService s, CancellationToken ct) =>
            {
                var r = await c.Request.ReadFromJsonAsync<EnterMediaSessionRequest>(ct) ??
                        throw new ArgumentException("A request is required.");
                if (r.RequestId == Guid.Empty || r.ChannelId != channelId)
                    throw new ArgumentException("Invalid media request.");
                ApiProblemResults.SetRequestId(c, r.RequestId);
                if (r.ExpectedExistingSessionId == Guid.Empty)
                    throw new MediaAccessException("MediaSessionConflict");
                var principal = RokatAccessAuthenticationHandler.RequirePrincipal(c);
                if (c.Request.Query.TryGetValue("recoverFromSessionId", out var source))
                {
                    if (source.Count != 1 || !Guid.TryParse(source[0], out var previous) || previous == Guid.Empty ||
                        r.ExpectedExistingSessionId.HasValue)
                        throw new MediaAccessException("MediaSessionConflict");
                    var recovered = await s.RecoverAsync(principal, channelId, previous, ct);
                    return Results.Ok(Grant(recovered.Access, recovered.Token));
                }

                var (access, token) = r.ExpectedExistingSessionId is { } expected
                    ? await s.TransferAsync(principal, channelId, expected, ct)
                    : await s.EnterAsync(principal, channelId, ct: ct);
                return Results.Ok(Grant(access, token));
            });
        endpoints.MapGet("/api/v1/media-sessions/current",
            async (HttpContext c, MediaSessionService s, CancellationToken ct) =>
            {
                var current = await s.GetCurrentSessionAsync(RokatAccessAuthenticationHandler.RequirePrincipal(c), ct);
                var response = current is null ? null : new CurrentMediaSessionResponse(
                    current.SessionId, current.ChannelId, current.ChannelName, current.DeviceId, current.DeviceName);
                return response is null
                    ? Results.Content("null", "application/json")
                    : Results.Json(response);
            });
        endpoints.MapGet("/api/v1/media-sessions/{sessionId:guid}",
            async (HttpContext c, Guid sessionId, MediaSessionService s, CancellationToken ct) =>
            {
                var status = await s.GetStatusAsync(RokatAccessAuthenticationHandler.RequirePrincipal(c),
                    sessionId, ct);
                return Results.Ok(new MediaSessionStatusResponse(status.SessionId, status.ChannelId, status.RoomId,
                    status.State.ToString(), status.IsCurrent, status.RevocationReason, status.CanReauthorize,
                    status.MicrophoneBitrateKbps, status.QualityPolicy, status.AuthorizedScreenShareQuality,
                    status.ScreenShareStopReason, status.AfkPlacement, status.MovedToChannelId,
                    status.MovedToChannelName));
            });
        endpoints.MapPut("/api/v1/media-sessions/{sessionId:guid}/output-state",
            async (HttpContext c, Guid sessionId, IMediaSessionStore store, CancellationToken ct) =>
            {
                var request = await c.Request.ReadFromJsonAsync<UpdateVoiceOutputStateRequest>(ct)
                              ?? throw new ArgumentException("A request is required.");
                ApiRequestReader.RequireRequestId(c, request.RequestId);
                await store.SetPlaybackStateAsync(RokatAccessAuthenticationHandler.RequirePrincipal(c), sessionId,
                    request.IsDeafened, request.WatchingScreenIdentity, ct);
                return Results.NoContent();
            });
        endpoints.MapDelete("/api/v1/media-sessions/{sessionId:guid}",
            async (HttpContext c, Guid sessionId, MediaSessionService s, CancellationToken ct) =>
            {
                var r = await c.Request.ReadFromJsonAsync<LeaveMediaSessionRequest>(ct) ??
                        throw new ArgumentException("A request is required.");
                if (r.RequestId == Guid.Empty || r.SessionId != sessionId)
                    throw new ArgumentException("Invalid media request.");
                ApiProblemResults.SetRequestId(c, r.RequestId);
                await s.LeaveAsync(RokatAccessAuthenticationHandler.RequirePrincipal(c), sessionId);
                return Results.NoContent();
            });
        endpoints.MapPost("/api/v1/media-sessions/{sessionId:guid}/screen-share",
            async (HttpContext c, Guid sessionId, MediaSessionService s, CancellationToken ct) =>
            {
                var request = await c.Request.ReadFromJsonAsync<AuthorizeScreenShareRequest>(ct) ??
                              throw new ArgumentException("A request is required.");
                ApiRequestReader.RequireRequestId(c, request.RequestId);
                var (access, token) = await s.AuthorizeScreenShareAsync(
                    RokatAccessAuthenticationHandler.RequirePrincipal(c), sessionId, request.Quality, ct);
                return Results.Ok(Grant(access, token));
            });
        endpoints.MapDelete("/api/v1/media-sessions/{sessionId:guid}/screen-share",
            async (HttpContext c, Guid sessionId, MediaSessionService s, CancellationToken ct) =>
            {
                var request = await c.Request.ReadFromJsonAsync<StopScreenShareRequest>(ct) ??
                              throw new ArgumentException("A request is required.");
                ApiRequestReader.RequireRequestId(c, request.RequestId);
                var (access, token) = await s.StopScreenShareAsync(
                    RokatAccessAuthenticationHandler.RequirePrincipal(c), sessionId);
                return Results.Ok(Grant(access, token));
            });
    }

    private static MediaSessionGrantResponse Grant(MediaSessionAccess access, MediaAccessToken token)
    {
        return new MediaSessionGrantResponse(access.SessionId, access.ChannelId, access.RoomId, access.Identity,
            access.RoomName,
            token.ServerUrl.ToString(), token.Token,
            token.ExpiresAt, access.PasswordVersion, MediaSourceNames.ToNames(access.Sources),
            MediaSourceNames.ToNames(access.AllowedSources),
            access.MicrophoneBitrateKbps, access.QualityPolicy, access.AuthorizedScreenShareQuality,
            access.ScreenShareStopReason);
    }
}
