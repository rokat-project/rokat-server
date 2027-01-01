namespace Rokat.Infrastructure.Operations;

/// <summary>Tracks a bounded news activity cleanup sweep for one server host.</summary>
public sealed class NewsActivityCleanupCursor
{
    private readonly Lock _gate = new();
    private long _cursor;
    private long? _ceiling;

    internal (long Cursor, long? Ceiling) Read()
    {
        lock (_gate) return (_cursor, _ceiling);
    }

    internal void Commit(long cursor, long? ceiling)
    {
        lock (_gate)
        {
            _cursor = cursor;
            _ceiling = ceiling;
        }
    }
}
