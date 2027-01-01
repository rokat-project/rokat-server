using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Rokat.Infrastructure.Media;

/// <summary>Bounds addressed SFU removal work while unconfirmed admissions remain the authoritative retry record.</summary>
public sealed class BotMediaRevocationQueue
{
    private readonly ConcurrentDictionary<Guid, byte> _scheduled = new();

    private readonly Channel<Guid> _pending = Channel.CreateBounded<Guid>(new BoundedChannelOptions(4096)
    { FullMode = BoundedChannelFullMode.Wait, SingleReader = false, SingleWriter = false });

    public void Schedule(Guid admissionId)
    {
        if (!_scheduled.TryAdd(admissionId, 0)) return;
        if (!_pending.Writer.TryWrite(admissionId)) _scheduled.TryRemove(admissionId, out _);
    }

    public void Complete(Guid admissionId)
    {
        _scheduled.TryRemove(admissionId, out _);
    }

    public IAsyncEnumerable<Guid> ReadAsync(CancellationToken cancellationToken)
    {
        return _pending.Reader.ReadAllAsync(cancellationToken);
    }
}
