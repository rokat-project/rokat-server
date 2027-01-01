using Rokat.Application.Concurrency;

namespace Rokat.Application.Channels;

/// <summary>Serializes selected event publication with retirement of replay prefixes outside database writer transactions.</summary>
public static class TextEventDeliveryGate
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static ValueTask<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        return SemaphoreLease.EnterAsync(Gate, cancellationToken);
    }
}
