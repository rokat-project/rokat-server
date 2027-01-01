namespace Rokat.Server.Network;

internal sealed record PublicNetworkIconResult(bool Allowed, byte[]? Icon);

/// <summary>Shares and caches one versioned public server icon without retaining scoped services.</summary>
internal sealed class PublicNetworkIconCache
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Guid _instanceId;
    private long _version = -1;
    private PublicNetworkIconResult? _cached;

    internal async Task<PublicNetworkIconResult> GetAsync(Guid instanceId, long version,
        Func<CancellationToken, Task<PublicNetworkIconResult>> create, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cached is not null && _instanceId == instanceId && _version == version && _cached.Allowed)
                return _cached;

            var result = await create(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Allowed)
            {
                _instanceId = instanceId;
                _version = version;
                _cached = result;
            }
            else
            {
                _cached = null;
            }
            return result;
        }
        finally { _gate.Release(); }
    }
}
