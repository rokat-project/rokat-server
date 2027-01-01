using Rokat.Application.Security;

namespace Rokat.Application.Media;

/// <summary>Coordinates authenticated media requests while the store rechecks admission and room permissions.</summary>
public sealed class MediaSessionService(
    IMediaSessionStore store,
    IMediaSessionTokenIssuer issuer,
    MediaOptions options)
{
    private static readonly TimeSpan CompletionTimeout = TimeSpan.FromSeconds(15);

    public async Task<(Channels.TextChannelRecord Channel, MediaSessionAccess Access,
        MediaAccessToken Token)> CreateTemporaryAsync(SessionPrincipal principal, Guid requestId, string name,
        CancellationToken ct = default)
    {
        options.RequireEnabled();
        var (channel, access) = await ((ITemporaryRoomStore)store).CreateTemporaryAsync(principal, requestId, name, ct);
        return (channel, access, issuer.Create(access));
    }

    public async Task<(Channels.TextChannelRecord Channel, MediaSessionAccess Access,
        MediaAccessToken Token)> CreateTemporaryWithTransferAsync(SessionPrincipal principal, Guid requestId,
        string name, Guid expectedExistingSessionId, CancellationToken ct = default)
    {
        options.RequireEnabled();
        var (channel, access) = await ((ITemporaryRoomStore)store).CreateTemporaryWithTransferAsync(principal,
            requestId, name, expectedExistingSessionId, ct);
        return (channel, access, issuer.Create(access));
    }

    public async Task DeleteTemporaryAsync(SessionPrincipal principal, Guid channelId)
    {
        using var completion = new CancellationTokenSource(CompletionTimeout);
        await ((ITemporaryRoomStore)store).DeleteTemporaryAsync(principal, channelId, completion.Token);
    }

    public async Task<(MediaSessionAccess Access, MediaAccessToken Token)> EnterAsync(SessionPrincipal principal,
        Guid channelId, CancellationToken ct = default)
    {
        options.RequireEnabled();
        var access = await store.EnterAsync(principal, channelId, ct);
        return (access, issuer.Create(access));
    }

    public async Task<(MediaSessionAccess Access, MediaAccessToken Token)> RecoverAsync(SessionPrincipal principal,
        Guid channelId, Guid previousSessionId, CancellationToken ct = default)
    {
        options.RequireEnabled();
        var access = await store.RecoverAsync(principal, channelId, previousSessionId, ct);
        return (access, issuer.Create(access));
    }

    public async Task<(MediaSessionAccess Access, MediaAccessToken Token)> TransferAsync(SessionPrincipal principal,
        Guid channelId, Guid expectedExistingSessionId, CancellationToken ct = default)
    {
        options.RequireEnabled();
        var access = await store.TransferAsync(principal, channelId, expectedExistingSessionId, ct);
        return (access, issuer.Create(access));
    }

    public Task<MediaSessionDeviceInfo?> GetCurrentSessionAsync(SessionPrincipal principal,
        CancellationToken ct = default) => store.GetCurrentSessionAsync(principal, ct);

    public async Task LeaveAsync(SessionPrincipal principal, Guid sessionId)
    {
        using var completion = new CancellationTokenSource(CompletionTimeout);
        await store.LeaveAsync(principal, sessionId, completion.Token);
    }

    /// <summary>Uses the current request's authenticated identity while the store rechecks session and room permissions.</summary>
    public Task<MediaSessionStatus> GetStatusAsync(SessionPrincipal principal, Guid sessionId,
        CancellationToken ct = default)
    {
        return store.GetStatusAsync(principal, sessionId, ct);
    }

    public async Task<(MediaSessionAccess Access, MediaAccessToken Token)> AuthorizeScreenShareAsync(
        SessionPrincipal principal,
        Guid sessionId,
        ScreenShareQualityDto quality, CancellationToken ct = default)
    {
        options.RequireEnabled();
        var access =
            await ((IScreenShareAuthorizationStore)store).AuthorizeScreenShareAsync(principal, sessionId, quality, ct);
        return (access, issuer.Create(access));
    }

    public async Task<(MediaSessionAccess Access, MediaAccessToken Token)> StopScreenShareAsync(
        SessionPrincipal principal,
        Guid sessionId)
    {
        using var completion = new CancellationTokenSource(CompletionTimeout);
        var access =
            await ((IScreenShareAuthorizationStore)store).StopScreenShareAsync(principal, sessionId, completion.Token);
        return (access, issuer.Create(access));
    }
}
