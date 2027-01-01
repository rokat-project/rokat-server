using Rokat.Application.Channels;
using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Channels;

/// <summary>Completes transient cleanup after a channel deletion has committed.</summary>
public sealed class ChannelDeletionService(
    IChannelDeletionStore store,
    IManagedChannelDeletionNotifier notifier,
    IMediaSessionStore media,
    ILogger<ChannelDeletionService> logger)
{
    public async Task DeleteAsync(SessionPrincipal actor, Guid channelId, Guid requestId, long expectedVersion,
        CancellationToken ct)
    {
        if (requestId == Guid.Empty || channelId == Guid.Empty || expectedVersion < 1)
            throw new TextChannelException("InvalidRequest", "A request ID, channel ID and positive version are required.");
        var kind = await store.DeleteAsync(actor, channelId, expectedVersion, ct);
        if (kind is null) return;

        // A committed deletion remains successful if the caller disconnects or a transient
        // subsystem fails. Each cleanup gets its own retry loop and deadline.
        await Task.WhenAll(
            CompleteAsync(token => notifier.DeletedAsync(channelId, kind.Value, token), "ChannelDeleteNotify"),
            CompleteAsync(token => media.ReconcileChannelAsync(channelId, token), "ChannelDeleteMedia"));
    }

    private async Task CompleteAsync(Func<CancellationToken, Task> action, string operation)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Exception? failure = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                await action(timeout.Token);
                return;
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            if (attempt == 2 || deadline.IsCancellationRequested) break;
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(150 * (attempt + 1)), deadline.Token);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                break;
            }
        }

        if (failure is not null)
            SafeWorkerFailure.Write(logger, failure, operation, failureCode: "PostCommitChannelCleanupFailed");
    }
}
