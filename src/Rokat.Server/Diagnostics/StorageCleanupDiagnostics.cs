namespace Rokat.Server.Diagnostics;

/// <summary>Keeps bounded operational status for storage maintenance without persisting a second growing journal.</summary>
public sealed class StorageCleanupDiagnostics(TimeProvider clock)
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, CleanupStatus> _categories = new(StringComparer.Ordinal);

    public void Started(string category)
    {
        lock (_sync)
        {
            var previous = Get(category);
            _categories[category] = previous with { Running = true, LastStartedAt = clock.GetUtcNow() };
        }
    }

    public void Succeeded(string category, int removed)
    {
        lock (_sync)
        {
            var previous = Get(category);
            _categories[category] = previous with
            {
                Running = false,
                LastSuccessfulAt = clock.GetUtcNow(),
                LastRemoved = removed,
                TotalRemoved = previous.TotalRemoved + removed,
                LastErrorCode = null
            };
        }
    }

    public void Failed(string category, string errorCode)
    {
        lock (_sync)
        {
            var previous = Get(category);
            _categories[category] = previous with
            {
                Running = false,
                LastErrorAt = clock.GetUtcNow(),
                LastErrorCode = errorCode
            };
        }
    }

    public IReadOnlyList<CleanupStatus> Read()
    {
        lock (_sync)
        {
            return (CleanupStatus[])[.. _categories.Values.OrderBy(x => x.Category, StringComparer.Ordinal)];
        }
    }

    private CleanupStatus Get(string category)
    {
        return _categories.GetValueOrDefault(category) ??
               new CleanupStatus(category, false, null, null, 0, null, null);
    }
}

public sealed record CleanupStatus(
    string Category,
    bool Running,
    DateTimeOffset? LastStartedAt,
    DateTimeOffset? LastSuccessfulAt,
    int LastRemoved,
    DateTimeOffset? LastErrorAt,
    string? LastErrorCode,
    long TotalRemoved = 0);
