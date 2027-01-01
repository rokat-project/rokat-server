using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;

namespace Rokat.Server.Security;

/// <summary>Rejects excess work through bounded framework rate limiters and disposable concurrency leases.</summary>
public sealed class ApiProtection : IDisposable
{
    private const int MaximumBuckets = 32768;
    private const int MaximumConcurrencyKeys = 16384;
    private const int MaximumPolicies = 128;
    private const int MaximumVerifiedCredentials = 8192;
    private static readonly TimeSpan IdleRetention = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan VerifiedCredentialLifetime = TimeSpan.FromMinutes(2);
    private static readonly Meter ProtectionMeter = new("Rokat.Server.Protection", "1.0");

    private static readonly Counter<long> Rejections = ProtectionMeter.CreateCounter<long>(
        "rokat.protection.rejections", "{rejection}", "Rejected admission decisions by fixed policy and reason.");

    private readonly Lock _gate = new();
    private readonly Dictionary<ProtectionKey, RateBucket> _buckets = [];
    private readonly LinkedList<ProtectionKey> _recency = [];
    private readonly Dictionary<ProtectionKey, ConcurrencyBudget> _active = [];
    private readonly Dictionary<string, ConcurrencyBudget> _policyActive = new(StringComparer.Ordinal);
    private readonly Dictionary<string, VerifiedCredential> _verifiedCredentials = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _verifiedRecency = new();
    private bool _disposed;

    /// <summary>Remembers only a recently verified admission identity; each accepted request still authenticates durably.</summary>
    public void RememberVerifiedCredential(string token, Guid userId, Guid sessionId,
        DateTimeOffset? accessExpiresAt = null)
    {
        var digest = CredentialDigest(token);
        if (digest is null || userId == Guid.Empty || sessionId == Guid.Empty) return;
        lock (_gate)
        {
            var now = Stopwatch.GetTimestamp();
            TrimVerifiedCredentials(now);
            if (_verifiedCredentials.Remove(digest, out var previous))
            {
                _verifiedRecency.Remove(previous.Node);
                if (previous.AccessExpiresAt is { } previousExpiry &&
                    (accessExpiresAt is null || previousExpiry < accessExpiresAt)) accessExpiresAt = previousExpiry;
            }

            var lifetime = VerifiedCredentialLifetime;
            if (accessExpiresAt is { } expiresAt)
            {
                var remaining = expiresAt - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero) return;
                if (remaining < lifetime) lifetime = remaining;
            }

            if (_verifiedCredentials.Count >= MaximumVerifiedCredentials && _verifiedRecency.First is { } oldest)
            {
                _verifiedCredentials.Remove(oldest.Value);
                _verifiedRecency.RemoveFirst();
            }

            var node = _verifiedRecency.AddLast(digest);
            _verifiedCredentials[digest] =
                new VerifiedCredential(userId, sessionId, now, lifetime, accessExpiresAt, node);
        }
    }

    /// <summary>Resolves a bounded admission hint without creating a principal or extending its verification lifetime.</summary>
    public bool TryGetVerifiedAdmission(string? token, out Guid userId, out Guid sessionId)
    {
        userId = Guid.Empty;
        sessionId = Guid.Empty;
        var digest = CredentialDigest(token);
        if (digest is null) return false;
        lock (_gate)
        {
            var now = Stopwatch.GetTimestamp();
            TrimVerifiedCredentials(now);
            if (!_verifiedCredentials.TryGetValue(digest, out var credential)) return false;
            if (Stopwatch.GetElapsedTime(credential.VerifiedAt, now) >= credential.Lifetime)
            {
                _verifiedCredentials.Remove(digest);
                _verifiedRecency.Remove(credential.Node);
                return false;
            }

            userId = credential.UserId;
            sessionId = credential.SessionId;
            return true;
        }
    }

    public void ForgetVerifiedCredential(string token)
    {
        var digest = CredentialDigest(token);
        if (digest is null) return;
        lock (_gate)
        {
            if (_verifiedCredentials.Remove(digest, out var credential))
                _verifiedRecency.Remove(credential.Node);
        }
    }

    public bool TryConsume(string policy, string key, int burst, double tokensPerSecond)
    {
        ValidateKey(policy, key);
        if (burst <= 0 || !double.IsFinite(tokensPerSecond) || tokensPerSecond <= 0)
            throw new ArgumentOutOfRangeException(nameof(burst));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var now = Stopwatch.GetTimestamp();
            var identity = new ProtectionKey(policy, key);
            if (!_buckets.TryGetValue(identity, out var bucket))
            {
                TrimIdle(now);
                if (_buckets.Count >= MaximumBuckets) return Reject(policy, "state-capacity");
                var node = _recency.AddLast(identity);
                bucket = new RateBucket(burst, tokensPerSecond, now, node);
                _buckets.Add(identity, bucket);
            }
            else
            {
                bucket.RequireConfiguration(burst, tokensPerSecond);
                bucket.UpdatedAt = now;
                _recency.Remove(bucket.Node);
                _recency.AddLast(bucket.Node);
            }

            return bucket.TryAcquire() || Reject(policy, "rate");
        }
    }

    public IDisposable? TryEnter(string policy, string key, int perIdentityLimit, int globalLimit)
    {
        ValidateKey(policy, key);
        if (perIdentityLimit <= 0 || globalLimit <= 0)
            throw new ArgumentOutOfRangeException(nameof(perIdentityLimit));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var identity = new ProtectionKey(policy, key);
            _active.TryGetValue(identity, out var active);
            _policyActive.TryGetValue(policy, out var total);
            active?.RequireLimit(perIdentityLimit);
            total?.RequireLimit(globalLimit);
            if (active?.AvailablePermits == 0 || total?.AvailablePermits == 0)
            {
                Reject(policy, "concurrency");
                return null;
            }

            if ((active is null && _active.Count >= MaximumConcurrencyKeys) ||
                (total is null && _policyActive.Count >= MaximumPolicies))
            {
                Reject(policy, "state-capacity");
                return null;
            }

            if (active is null) _active.Add(identity, active = new ConcurrencyBudget(perIdentityLimit));
            if (total is null) _policyActive.Add(policy, total = new ConcurrencyBudget(globalLimit));
            var identityLease = active.Limiter.AttemptAcquire();
            var policyLease = total.Limiter.AttemptAcquire();
            if (identityLease.IsAcquired && policyLease.IsAcquired)
                return new Permit(this, identity, identityLease, policyLease);

            Exit(identity, identityLease, policyLease);
            Reject(policy, "concurrency");
            return null;
        }
    }

    public static string ClientKey(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new System.Net.IPAddress(bytes) + "/64";
    }

    public static Task RejectAsync(HttpContext context)
    {
        context.Response.Headers.RetryAfter = "1";
        context.Response.Headers.CacheControl = "no-store";
        return ApiProblemResults.From(new Rokat.Application.Channels.TextChannelException(
            "RateLimited", "Try again after the indicated delay."), context).ExecuteAsync(context);
    }

    private static bool Reject(string policy, string reason)
    {
        Rejections.Add(1, new KeyValuePair<string, object?>("policy", policy),
            new KeyValuePair<string, object?>("reason", reason));
        return false;
    }

    private void TrimIdle(long now)
    {
        while (_recency.First is { } first &&
               Stopwatch.GetElapsedTime(_buckets[first.Value].UpdatedAt, now) >= IdleRetention)
        {
            _buckets.Remove(first.Value, out var bucket);
            bucket!.Dispose();
            _recency.RemoveFirst();
        }
    }

    private void TrimVerifiedCredentials(long now)
    {
        while (_verifiedRecency.First is { } first &&
               Stopwatch.GetElapsedTime(_verifiedCredentials[first.Value].VerifiedAt, now) >=
               _verifiedCredentials[first.Value].Lifetime)
        {
            _verifiedCredentials.Remove(first.Value);
            _verifiedRecency.RemoveFirst();
        }
    }

    private static string? CredentialDigest(string? token)
    {
        if (token is not { Length: > 0 and <= 4096 }) return null;

        Span<byte> utf8 = stackalloc byte[Encoding.UTF8.GetMaxByteCount(token.Length)];
        var written = Encoding.UTF8.GetBytes(token.AsSpan(), utf8);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(utf8[..written], hash);
        return Convert.ToHexString(hash);
    }

    private void Exit(ProtectionKey identity, RateLimitLease identityLease, RateLimitLease policyLease)
    {
        lock (_gate)
        {
            identityLease.Dispose();
            policyLease.Dispose();
            if (_active.TryGetValue(identity, out var active) && active.ActivePermits == 0)
            {
                _active.Remove(identity);
                active.Dispose();
            }

            if (!(_policyActive.TryGetValue(identity.Policy, out var total) && total.ActivePermits == 0)) return;

            _policyActive.Remove(identity.Policy);
            total.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var bucket in _buckets.Values) bucket.Dispose();
            foreach (var budget in _active.Values) budget.Dispose();
            foreach (var budget in _policyActive.Values) budget.Dispose();
            _buckets.Clear();
            _recency.Clear();
            _active.Clear();
            _policyActive.Clear();
            _verifiedCredentials.Clear();
            _verifiedRecency.Clear();
        }
    }

    private static void ValidateKey(string policy, string key)
    {
        if (string.IsNullOrWhiteSpace(policy) || policy.Length > 128 ||
            string.IsNullOrWhiteSpace(key) || key.Length > 256)
            throw new ArgumentException("Protection identities must be bounded and non-empty.");
    }

    private readonly record struct ProtectionKey(string Policy, string Identity);

    private sealed record VerifiedCredential(
        Guid UserId,
        Guid SessionId,
        long VerifiedAt,
        TimeSpan Lifetime,
        DateTimeOffset? AccessExpiresAt,
        LinkedListNode<string> Node);

    /// <summary>Owns a timer-free token limiter and its position in the bounded idle eviction list.</summary>
    private sealed class RateBucket : IDisposable
    {
        private readonly int _burst;
        private readonly double _tokensPerSecond;
        private readonly TokenBucketRateLimiterOptions _options;
        private TokenBucketRateLimiter _limiter;
        private bool _used;

        internal RateBucket(int burst, double tokensPerSecond, long updatedAt, LinkedListNode<ProtectionKey> node)
        {
            _burst = burst;
            _tokensPerSecond = tokensPerSecond;
            _options = new TokenBucketRateLimiterOptions
            {
                TokenLimit = burst,
                TokensPerPeriod = burst,
                ReplenishmentPeriod = TimeSpan.FromSeconds(burst / tokensPerSecond),
                AutoReplenishment = false,
                QueueLimit = 0,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst
            };
            _limiter = new TokenBucketRateLimiter(_options);
            UpdatedAt = updatedAt;
            Node = node;
        }

        internal long UpdatedAt { get; set; }
        internal LinkedListNode<ProtectionKey> Node { get; }

        internal void RequireConfiguration(int burst, double tokensPerSecond)
        {
            if (_burst != burst || !_tokensPerSecond.Equals(tokensPerSecond))
                throw new InvalidOperationException("One admission identity must use a fixed token budget.");
        }

        internal bool TryAcquire()
        {
            if (_used)
            {
                // Manual replenishment uses elapsed monotonic time continuously, without one timer per identity.
                _limiter.TryReplenish();
                if (_limiter.IdleDuration.HasValue)
                {
                    // A full framework bucket retains its old refill timestamp. Start a fresh full bucket so idle
                    // time cannot refill the first consumed token again on the next request.
                    _limiter.Dispose();
                    _limiter = new TokenBucketRateLimiter(_options);
                }
            }

            _used = true;
            using var lease = _limiter.AttemptAcquire();
            return lease.IsAcquired;
        }

        public void Dispose()
        {
            _limiter.Dispose();
        }
    }

    /// <summary>Owns a no-queue concurrency limiter and derives active work from its available permits.</summary>
    private sealed class ConcurrencyBudget(int limit) : IDisposable
    {
        internal ConcurrencyLimiter Limiter { get; } = new(new ConcurrencyLimiterOptions
        {
            PermitLimit = limit,
            QueueLimit = 0,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        });

        internal int AvailablePermits => (int)Limiter.GetStatistics()!.CurrentAvailablePermits;
        internal int ActivePermits => limit - AvailablePermits;

        internal void RequireLimit(int requested)
        {
            if (limit != requested)
                throw new InvalidOperationException("One admission identity must use a fixed concurrency limit.");
        }

        public void Dispose()
        {
            Limiter.Dispose();
        }
    }

    /// <summary>Releases a concurrency slot exactly once even when a connection closes on multiple paths.</summary>
    private sealed class Permit(
        ApiProtection owner,
        ProtectionKey identity,
        RateLimitLease identityLease,
        RateLimitLease policyLease) : IDisposable
    {
        private ApiProtection? _owner = owner;

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.Exit(identity, identityLease, policyLease);
        }
    }
}
