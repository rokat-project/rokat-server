using Rokat.Application.Security;

namespace Rokat.Application.Channels;

public sealed record RealtimeAudienceSession(Guid SessionId, Guid UserId);

public sealed record RealtimeAudienceSessionState(
    Guid SessionId,
    Guid UserId,
    string AccessTokenHash,
    string DisplayName);

/// <summary>Reads durable sessions with current password provenance and profile bans in bounded batches.</summary>
public interface IRealtimeAudienceStore
{
    Task<IReadOnlyList<RealtimeAudienceSessionState>> GetUsableSessionsAsync(IReadOnlyCollection<Guid> sessionIds,
        DateTimeOffset now, CancellationToken cancellationToken = default);
}

/// <summary>Exposes a publication-local admission result without granting absent identities or channels.</summary>
public sealed class RealtimeAudienceAdmission(
    IReadOnlySet<RealtimeAudienceSession> usableSessions,
    IReadOnlyDictionary<Guid, string> displayNames,
    ChannelPermissionBatch permissions)
{
    public IReadOnlySet<RealtimeAudienceSession> UsableSessions { get; } = usableSessions;
    public IReadOnlyDictionary<Guid, string> DisplayNames { get; } = displayNames;

    public EffectiveChannelPermissions GetPermissions(Guid userId, Guid channelId)
    {
        return permissions.GetEffective(userId, channelId);
    }
}

/// <summary>Checks an entire realtime audience once and shares fresh permissions across its changed channels.</summary>
public sealed class RealtimeAudienceService(
    IRealtimeAudienceStore store,
    IChannelAuthorizationStore authorization,
    ITokenDigest digest,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<RealtimeAudienceAdmission> CheckAsync(IReadOnlyCollection<RealtimeAudienceSession> candidates,
        IReadOnlyCollection<Guid> channelIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(channelIds);
        return await CheckCoreAsync(candidates, channelIds, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Checks sessions and permissions for a sparse set of subscribed user and channel pairs.</summary>
    public Task<RealtimeAudienceAdmission> CheckSparseAsync(IReadOnlyCollection<RealtimeAudienceSession> candidates,
        IReadOnlyCollection<(Guid UserId, Guid ChannelId)> permissionPairs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(permissionPairs);
        return CheckCoreAsync(candidates, null, permissionPairs, cancellationToken);
    }

    private async Task<RealtimeAudienceAdmission> CheckCoreAsync(
        IReadOnlyCollection<RealtimeAudienceSession> candidates,
        IReadOnlyCollection<Guid>? channelIds,
        IReadOnlyCollection<(Guid UserId, Guid ChannelId)>? permissionPairs,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var requested = candidates.Where(x => x.SessionId != Guid.Empty && x.UserId != Guid.Empty).ToHashSet();
        var usable = new HashSet<RealtimeAudienceSession>();
        var names = new Dictionary<Guid, string>();
        if (requested.Count > 0)
        {
            var states = await store.GetUsableSessionsAsync((Guid[])[.. requested.Select(x => x.SessionId).Distinct()],
                _clock.GetUtcNow(), cancellationToken);
            foreach (var state in states)
            {
                var candidate = new RealtimeAudienceSession(state.SessionId, state.UserId);
                if (!requested.Contains(candidate) || !digest.IsCurrent(state.AccessTokenHash)) continue;
                usable.Add(candidate);
                names[state.UserId] = state.DisplayName;
            }
        }

        ChannelPermissionBatch permissions;
        if (permissionPairs is null)
        {
            permissions = names.Count == 0 || channelIds!.Count == 0
                ? new ChannelPermissionBatch(new Dictionary<Guid, ChannelPermission>(),
                    new Dictionary<(Guid, Guid), EffectiveChannelPermissions>())
                : await authorization.GetEffectiveBatchAsync((Guid[])[.. names.Keys], channelIds, cancellationToken);
        }
        else
        {
            var currentPairs = permissionPairs.Where(pair => names.ContainsKey(pair.UserId) && pair.ChannelId != Guid.Empty)
                .Distinct().ToArray();
            permissions = currentPairs.Length == 0
                ? new ChannelPermissionBatch(new Dictionary<Guid, ChannelPermission>(),
                    new Dictionary<(Guid, Guid), EffectiveChannelPermissions>())
                : await authorization.GetEffectiveBatchAsync(currentPairs, cancellationToken);
        }
        return new RealtimeAudienceAdmission(usable, names, permissions);
    }
}
