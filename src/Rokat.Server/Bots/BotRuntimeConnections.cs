using Rokat.Application.Bots;

namespace Rokat.Server.Bots;

/// <summary>Keeps bounded bot-only socket leases, token bindings and replay cursors without registering human presence.</summary>
public sealed class BotRuntimeConnections(TimeProvider clock, BotUpdateSignal? updates = null) : IBotOnlinePresence
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = [];
    private readonly Dictionary<string, BotUpdateStream> _streams = [];
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(45);

    public void Register(string connectionId, BotPrincipal principal, string token, Action abort)
    {
        lock (_gate)
        {
            if (_entries.Count >= 4096 ||
                _entries.Values.Count(x => x.Principal.InstallationId == principal.InstallationId) >= 16 ||
                _entries.Values.Count(x => x.Principal.SessionId == principal.SessionId) >= 8)
                throw new InvalidOperationException("The connection budget is exhausted.");
            _entries[connectionId] = new Entry(principal, token, clock.GetUtcNow().Add(Lease), abort);
            updates?.Notify();
        }
    }

    public bool IsOnline(Guid installationId)
    {
        lock (_gate)
        {
            return _entries.Values.Any(x =>
                x.Principal.InstallationId == installationId && x.ExpiresAt > clock.GetUtcNow());
        }
    }

    public BotRuntimeConnection? Get(string connectionId)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(connectionId, out var entry) ? new BotRuntimeConnection(entry.Principal, entry.Token, entry.ExpiresAt) : null;
        }
    }

    internal void AppendLeaseSnapshotsTo(List<(string Id, string Token, DateTimeOffset ExpiresAt)> destination)
    {
        lock (_gate)
        {
            destination.EnsureCapacity(destination.Count + _entries.Count);
            foreach (var (id, entry) in _entries)
                destination.Add((id, entry.Token, entry.ExpiresAt));
        }
    }

    public void Touch(string connectionId)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(connectionId, out var entry)) entry.ExpiresAt = clock.GetUtcNow().Add(Lease);
        }
    }

    public void Renew(string connectionId, BotPrincipal principal, string token)
    {
        lock (_gate)
        {
            var entry = _entries[connectionId];
            if (entry.Principal != principal)
                throw new InvalidOperationException("The connection identity cannot change.");
            entry.Token = token;
            entry.ExpiresAt = clock.GetUtcNow().Add(Lease);
        }
    }

    public BotUpdateStream? BeginUpdates(string connectionId)
    {
        lock (_gate)
        {
            if (!_entries.ContainsKey(connectionId) || _streams.ContainsKey(connectionId)) return null;
            return _streams[connectionId] = new BotUpdateStream();
        }
    }

    public void EndUpdates(string connectionId, BotUpdateStream stream)
    {
        lock (_gate)
        {
            if (_streams.GetValueOrDefault(connectionId) == stream) _streams.Remove(connectionId);
        }
    }

    public bool Acknowledge(string connectionId, Guid deliveryId)
    {
        lock (_gate)
        {
            return _streams.TryGetValue(connectionId, out var stream) && stream.Acknowledge(deliveryId);
        }
    }

    public void Remove(string connectionId)
    {
        lock (_gate)
        {
            if (_entries.Remove(connectionId)) updates?.Notify();
            if (_streams.Remove(connectionId, out var stream)) stream.Stop();
        }
    }

    public void Terminate(string connectionId, string expectedToken) => Terminate(connectionId, expectedToken, null);

    internal void TerminateIfExpired(string connectionId, string expectedToken, DateTimeOffset now) =>
        Terminate(connectionId, expectedToken, now);

    private void Terminate(string connectionId, string expectedToken, DateTimeOffset? expiresAtOrBefore)
    {
        Action? abort = null;
        lock (_gate)
        {
            if (_entries.TryGetValue(connectionId, out var entry) && entry.Token == expectedToken &&
                (expiresAtOrBefore is null || entry.ExpiresAt <= expiresAtOrBefore.Value))
            {
                _entries.Remove(connectionId);
                if (_streams.Remove(connectionId, out var stream)) stream.Stop();
                abort = entry.Abort;
            }
        }

        if (abort is null) return;
        updates?.Notify();
        abort();
    }

    /// <summary>Owns mutable socket state while the registry gate protects updates against concurrent heartbeat and delivery.</summary>
    private sealed class Entry(BotPrincipal principal, string token, DateTimeOffset expires, Action abort)
    {
        public BotPrincipal Principal { get; } = principal;
        public string Token { get; set; } = token;
        public DateTimeOffset ExpiresAt { get; set; } = expires;
        public Action Abort { get; } = abort;
    }
}

public sealed record BotRuntimeConnection(BotPrincipal Principal, string Token, DateTimeOffset ExpiresAt);
