using System.Diagnostics;
using System.Text.Json;
using Rokat.Application.Channels;
using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Domain.Media;

namespace Rokat.Server.Media.Sfu;

public sealed partial class SfuSignalingGateway
{
    private static async Task<MediaSignalingAccess> AuthorizeRenewalAsync(IServiceScopeFactory scopes,
        MediaSignalingPermit permit, CancellationToken ct)
    {
        // The normal control loop may be using its own scoped database context.
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IMediaSignalingAdmissionStore>();
        return await store.AuthorizeSignalingAsync(permit.Identity, permit.RoomName, ct).ConfigureAwait(false);
    }

    private static Task SendTurnResultAsync(SfuPeer peer, long requestId, string status, CancellationToken ct) =>
        peer.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new TurnRenewReply("turn-renew", requestId, status),
            JsonOptions), ct);

    /// <summary>Owns one in-flight TURN extension without occupying the ordered SFU control reply channel.</summary>
    internal sealed class TurnRenewals(SfuPeer peer, MediaSignalingPermit permit, ILogger logger,
        CancellationToken session, Func<CancellationToken, Task<MediaSignalingAccess>> authorize,
        Func<byte[], CancellationToken, Task> send)
    {
        private sealed record Pending(long Id, TaskCompletionSource<string> Result);

        private Pending? _pending;
        private readonly Lock _deadlineGate = new();
        private CancellationTokenSource? _deadline;
        private long _lastRequest;
        private long _lastStarted;
        public Task Completion { get; private set; } = Task.CompletedTask;

        // Only the downstream reader starts work. Neither a stalled access check nor
        // a missing renewal reply may block an actual ICE restart.
        public bool TryStart(long id, string relay)
        {
            if (session.IsCancellationRequested || !Completion.IsCompleted || id <= _lastRequest ||
                _lastStarted != 0 && Stopwatch.GetElapsedTime(_lastStarted) < TimeSpan.FromSeconds(2))
                return false;
            _lastStarted = Stopwatch.GetTimestamp();
            _lastRequest = id;
            Completion = RunAsync(id, relay);
            return true;
        }

        public bool ConsumeReply(byte[] response)
        {
            if (response.Length > MaximumControlBytes ||
                JsonSerializer.Deserialize<TurnRenewReply>(response, JsonOptions) is not { Type: "turn-renew" } reply)
                return false;
            var pending = Volatile.Read(ref _pending);
            if (pending?.Id == reply.RequestId)
                pending.Result.TrySetResult(reply.Status is "renewed" or "unsupported" ? reply.Status : "retry");
            return true;
        }

        public void PrioritizeRecovery()
        {
            // The two admission checks use different scopes but share the room lock.
            lock (_deadlineGate) _deadline?.Cancel();
        }

        private async Task RunAsync(long id, string relay)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(session);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            lock (_deadlineGate) _deadline = deadline;
            await Task.Yield();
            try
            {
                var status = await RequestAsync(id, relay, deadline.Token).ConfigureAwait(false);
                logger.LogInformation("SFU TURN renewal completed. Status={Status}", status);
                await SendTurnResultAsync(peer, id, status, session).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (session.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Revocation or a failure writing to a signaling socket is terminal.
                logger.LogDebug("TURN session closed. Failure={Failure}", error.GetType().Name);
                peer.CloseConnection();
            }
            finally
            {
                lock (_deadlineGate) _deadline = null;
            }
        }

        private async Task<string> RequestAsync(long id, string relay, CancellationToken ct)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                MediaSignalingAccess access;
                try
                {
                    access = await authorize(ct).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not (MediaAccessException or UnauthorizedAccessException or
                    SessionRevokedException or SessionExpiredException or TextChannelException or
                    OperationCanceledException or OutOfMemoryException))
                {
                    logger.LogWarning("TURN authorization unavailable. Failure={Failure}", error.GetType().Name);
                    return "retry";
                }
                if (access.Access.ChannelId != peer.ChannelId || access.Access.UserId != permit.UserId ||
                    access.Access.AuthSessionId != permit.AuthSessionId || access.Access.Identity != permit.Identity ||
                    access.Access.RoomName != permit.RoomName || access.Revoked.IsCancellationRequested)
                    throw new UnauthorizedAccessException();

                var pending = new Pending(id, new(TaskCreationOptions.RunContinuationsAsynchronously));
                var payload = JsonSerializer.SerializeToUtf8Bytes(new TurnRenewCommand("turn-renew", id, relay), JsonOptions);
                await peer.RunControlAsync(async () =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (!peer.Connected || access.Revoked.IsCancellationRequested) throw new UnauthorizedAccessException();
                    Volatile.Write(ref _pending, pending);
                    // Cancelling an in-progress WebSocket write aborts the shared connection.
                    await send(payload, session).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
                return await pending.Result.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!session.IsCancellationRequested)
            {
                return "retry";
            }
            finally
            {
                Volatile.Write(ref _pending, null);
            }
        }
    }
}
