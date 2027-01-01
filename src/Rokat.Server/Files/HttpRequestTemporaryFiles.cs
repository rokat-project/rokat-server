using Rokat.Infrastructure.Files;

namespace Rokat.Server.Files;

/// <summary>Reclaims private multipart spool files while retaining every file that may belong to an active request.</summary>
public sealed class HttpRequestTemporaryFiles(string directory, TimeProvider clock) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<long, DateTimeOffset> _requests = new();

    private readonly TemporaryFileCleanup _cleanup = new(directory, "ASPNETCORE_*.tmp", name =>
        name.Length == 51 && name.StartsWith("ASPNETCORE_", StringComparison.Ordinal) &&
        name.EndsWith(".tmp", StringComparison.Ordinal) && Guid.TryParseExact(name.AsSpan(11, 36), "D", out _));

    private long _nextRequest;

    public IDisposable EnterRequest()
    {
        lock (_gate)
        {
            var id = ++_nextRequest;
            _requests.Add(id, clock.GetUtcNow());
            return new RequestLease(() =>
            {
                lock (_gate)
                {
                    _requests.Remove(id);
                }
            });
        }
    }

    public int Cleanup(DateTimeOffset cutoff)
    {
        lock (_gate)
        {
            // ASP.NET generates a new random spool name after request admission. A long-running request
            // can therefore own only files newer than its start, even after the configured TTL elapses.
            if (_requests.Count == 0) return _cleanup.DeleteOld(cutoff, _ => true);

            var firstActiveRequest = _requests.Values.Min();
            if (firstActiveRequest < cutoff) cutoff = firstActiveRequest;
            return _cleanup.DeleteOld(cutoff, _ => true);
        }
    }

    public void Dispose()
    {
        _cleanup.Dispose();
    }

    /// <summary>Retains multipart request ownership until ASP.NET disposes the response and buffered form.</summary>
    private sealed class RequestLease(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose()
        {
            Interlocked.Exchange(ref _release, null)?.Invoke();
        }
    }
}
