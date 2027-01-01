using Rokat.Application.Channels;
using Rokat.Application.Security;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Realtime;

namespace Rokat.Server.Security;

/// <summary>Exposes read positions and channel mute preferences shared across one profile's devices.</summary>
public static class ProfileSyncEndpoints
{
    public static void MapProfileSyncEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/profiles/me/read-positions", ReadPositionsAsync);
        endpoints.MapPut("/api/v1/profiles/me/read-positions", UpdateReadPositionAsync);
        endpoints.MapGet("/api/v1/profiles/me/channel-preferences", ReadChannelPreferencesAsync);
        endpoints.MapPut("/api/v1/profiles/me/channel-preferences", UpdateChannelPreferenceAsync);
    }

    private static async Task<IResult> ReadPositionsAsync(HttpContext context, ProfileSyncStore store,
        ITextChannelStore channels, CancellationToken cancellationToken)
    {
        var principal = RequireProfile(context);
        context.Response.Headers.CacheControl = "no-store";
        var positions = await store.GetReadPositionsAsync(principal.UserId, cancellationToken);
        var accessible = await channels.GetChannelsAsync(principal.UserId, (Guid[])[.. positions.Select(item => item.ScopeId)],
            cancellationToken);
        return Results.Ok(positions.Where(item => accessible.TryGetValue(item.ScopeId, out var channel) && channel.CanRead)
            .ToArray());
    }

    private static async Task<IResult> UpdateReadPositionAsync(HttpContext context,
        UpdateProfileReadPositionRequest request, ProfileSyncStore store, ITextChannelStore channels,
        RealtimeConnectionRegistry realtime, CancellationToken cancellationToken)
    {
        ApiRequestReader.RequireRequestId(context, request.RequestId);
        if (request.ScopeId == Guid.Empty || request.Sequence < 0)
            throw new ArgumentException("The read position is invalid.");
        var principal = RequireProfile(context);
        await RequireReadableScopeAsync(channels, principal.UserId, request.ScopeId, cancellationToken);
        context.Response.Headers.CacheControl = "no-store";
        var saved = await store.AdvanceReadPositionAsync(principal, request.ScopeId, request.Sequence, cancellationToken);
        await realtime.NotifyProfileSettingsAsync(principal, new ProfileSettingsChangedNotice(ReadPosition: saved));
        return Results.Ok(saved);
    }

    private static async Task<IResult> ReadChannelPreferencesAsync(HttpContext context, ProfileSyncStore store,
        ITextChannelStore channels, CancellationToken cancellationToken)
    {
        var principal = RequireProfile(context);
        context.Response.Headers.CacheControl = "no-store";
        var preferences = await store.GetChannelPreferencesAsync(principal.UserId, cancellationToken);
        var accessible = await channels.GetChannelsAsync(principal.UserId,
            (Guid[])[.. preferences.Select(item => item.ScopeId)], cancellationToken);
        return Results.Ok(preferences.Where(item => accessible.TryGetValue(item.ScopeId, out var channel) && channel.CanRead)
            .ToArray());
    }

    private static async Task<IResult> UpdateChannelPreferenceAsync(HttpContext context,
        UpdateProfileChannelPreferenceRequest request, ProfileSyncStore store, ITextChannelStore channels,
        RealtimeConnectionRegistry realtime, CancellationToken cancellationToken)
    {
        ApiRequestReader.RequireRequestId(context, request.RequestId);
        if (request.ScopeId == Guid.Empty) throw new ArgumentException("The preference scope is invalid.");
        var principal = RequireProfile(context);
        await RequireReadableScopeAsync(channels, principal.UserId, request.ScopeId, cancellationToken);
        context.Response.Headers.CacheControl = "no-store";
        var saved = await store.SetChannelMutedAsync(principal, request.ScopeId, request.IsMuted, cancellationToken);
        await realtime.NotifyProfileSettingsAsync(principal, new ProfileSettingsChangedNotice(ChannelPreference: saved));
        return Results.Ok(saved);
    }

    private static async Task RequireReadableScopeAsync(ITextChannelStore channels, Guid userId, Guid scopeId,
        CancellationToken cancellationToken)
    {
        if (await channels.GetChannelAsync(userId, scopeId, cancellationToken) is not { CanRead: true })
            throw new ConnectionSecurityException("The channel or topic is not readable.", ApiErrorCodes.Forbidden);
    }

    private static SessionPrincipal RequireProfile(HttpContext context)
    {
        var principal = RokatAccessAuthenticationHandler.RequirePrincipal(context);
        return principal.IsBot
            ? throw new ConnectionSecurityException("A profile session is required.", ApiErrorCodes.Forbidden)
            : principal;
    }
}
