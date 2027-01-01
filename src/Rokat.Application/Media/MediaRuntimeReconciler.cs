namespace Rokat.Application.Media;

/// <summary>Reconciles room admissions with the current media runtime state.</summary>
public sealed class MediaRuntimeReconciler(IMediaSessionStore store)
{
    public async Task RunOnceAsync(bool closeAll = false, CancellationToken cancellationToken = default)
    {
        if (closeAll) await store.CloseAllAsync(cancellationToken);
        await store.ReconcileAsync(cancellationToken);
    }
}
