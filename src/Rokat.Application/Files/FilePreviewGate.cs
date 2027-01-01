using Rokat.Application.Concurrency;

namespace Rokat.Application.Files;

/// <summary>Coordinates derivative publication and reconciliation without holding shared file-reference or SQLite leases.</summary>
public static class FilePreviewGate
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static ValueTask<IDisposable> EnterAsync(CancellationToken cancellationToken = default)
    {
        return SemaphoreLease.EnterAsync(Gate, cancellationToken);
    }
}
