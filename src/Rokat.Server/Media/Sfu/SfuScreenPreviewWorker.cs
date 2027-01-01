using System.Diagnostics;
using System.Threading.Channels;
using Rokat.Application.Media;
using Rokat.Contracts.Media;

namespace Rokat.Server.Media.Sfu;

/// <summary>Processes bounded, best-effort preview traffic outside the ordered signaling loop.</summary>
internal sealed class SfuScreenPreviewWorker : IAsyncDisposable
{
    private readonly Channel<byte[]> _requests = CreateChannel(2);
    private readonly Channel<byte[]> _frames = CreateChannel(1);
    private readonly ScreenPreviewFragments _parts = new();
    private readonly CancellationTokenSource _lifetime;
    private readonly Task _completion;

    public SfuScreenPreviewWorker(SfuRoomRegistry room, IServiceScopeFactory scopes, SfuPeer peer,
        ILogger logger, CancellationToken session)
    {
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(session);
        _completion = Task.WhenAll(
            RunAsync(_requests.Reader, "screen-preview-request", 4, room, scopes, peer, logger),
            RunAsync(_frames.Reader, "screen-preview-frame", 2, room, scopes, peer, logger));
    }

    private static Channel<byte[]> CreateChannel(int capacity) =>
        Channel.CreateBounded<byte[]>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false
        });

    /// <summary>Enqueues a bounded message without waiting for admission checks or a socket write.</summary>
    public void TryQueue(byte[] message, string type)
    {
        if (_lifetime.IsCancellationRequested || message.Length > ScreenPreviewFragments.ControlLimit) return;
        if (type == "screen-preview-request")
            _requests.Writer.TryWrite(message);
        else if (type == "screen-preview-frame")
            _frames.Writer.TryWrite(message);
        else if (type == "screen-preview-part" && _parts.Accept(message) is { } frame)
            _frames.Writer.TryWrite(frame);
    }

    private async Task RunAsync(ChannelReader<byte[]> reader, string type, int limitPerTwoSeconds,
        SfuRoomRegistry room, IServiceScopeFactory scopes, SfuPeer peer, ILogger logger)
    {
        var ct = _lifetime.Token;
        var window = Stopwatch.GetTimestamp();
        var count = 0;
        try
        {
            await foreach (var message in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (ct.IsCancellationRequested || !peer.CanReceiveScreenPreview) return;
                var now = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(window, now) >= TimeSpan.FromSeconds(2))
                {
                    window = now;
                    count = 0;
                }
                if (count >= limitPerTwoSeconds) continue;
                count++;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    // Admission checks use their own scope, independent of normal media controls.
                    await using var scope = scopes.CreateAsyncScope();
                    var admissions = scope.ServiceProvider.GetRequiredService<IMediaSignalingAdmissionStore>();
                    await new SfuScreenPreviewRelay(room, admissions).HandleAsync(message, type, peer, deadline.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    logger.LogDebug("Screen preview unavailable. Failure={Failure}", error.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        _requests.Writer.TryComplete();
        _frames.Writer.TryComplete();
        await _completion.ConfigureAwait(false);
        _lifetime.Dispose();
    }
}
