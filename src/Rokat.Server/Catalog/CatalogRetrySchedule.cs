namespace Rokat.Server.Catalog;

/// <summary>Schedules independent retries with positive jitter after the server's requested delay.</summary>
internal sealed class CatalogRetrySchedule
{
    private int _failures;
    internal DateTimeOffset Due { get; private set; } = DateTimeOffset.MinValue;

    internal void Success(DateTimeOffset next)
    {
        _failures = 0;
        Due = next;
    }

    internal void Failure(DateTimeOffset now, TimeSpan? retryAfter, double jitter)
    {
        _failures = Math.Min(_failures + 1, 10);
        var delay = Delay(_failures, retryAfter, jitter);
        Due = delay >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay;
    }

    internal static TimeSpan Delay(int failures, TimeSpan? retryAfter, double jitter)
    {
        var seconds = Math.Max(Math.Min(5 * Math.Pow(2, Math.Clamp(failures - 1, 0, 9)), 1800),
            Math.Max(0, retryAfter?.TotalSeconds ?? 0));
        return TimeSpan.FromSeconds(Math.Min(seconds * (1 + Math.Clamp(jitter, 0, 1) * .2),
            TimeSpan.MaxValue.TotalSeconds - 1));
    }

    internal static TimeSpan? RetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        var value = response.Headers.RetryAfter?.Delta ??
                    (response.Headers.RetryAfter?.Date is { } date ? date - now : null);
        return value > TimeSpan.Zero ? value : null;
    }
}
