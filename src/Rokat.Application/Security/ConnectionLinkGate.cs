using Rokat.Application.Concurrency;

namespace Rokat.Application.Security;

/// <summary>Serializes reference creation, revocation and tagged admissions before their database transactions begin.</summary>
public sealed class ConnectionLinkGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public Task<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        return SemaphoreLease.EnterAsync(_gate, cancellationToken).AsTask();
    }
}
