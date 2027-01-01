using System.Net;
using System.Threading.Channels;
using Microsoft.AspNetCore.Connections;
using Rokat.Contracts.Transport;

namespace Rokat.Server.Hosting;

/// <summary>Hands a dedicated HTTP/1.1 upgrade to Kestrel without an internal TCP port or forwarding bearer headers.</summary>
internal sealed class UpgradeListener : EndPoint, IConnectionListener, IConnectionListenerFactory,
    IConnectionListenerFactorySelector
{
    private readonly Channel<ConnectionContext> _queue = Channel.CreateBounded<ConnectionContext>(
        new BoundedChannelOptions(256) { SingleReader = true, SingleWriter = false });

    public EndPoint EndPoint => this;
    public override string ToString() => "rokat-upgrade";
    public bool CanBind(EndPoint endpoint) => ReferenceEquals(endpoint, this);

    public ValueTask<IConnectionListener> BindAsync(EndPoint endpoint, CancellationToken cancellationToken = default)
    {
        if (!CanBind(endpoint)) throw new InvalidOperationException("Unknown upgrade endpoint.");
        return ValueTask.FromResult<IConnectionListener>(this);
    }

    public async ValueTask<ConnectionContext?> AcceptAsync(CancellationToken cancellationToken = default)
    {
        while (await _queue.Reader.WaitToReadAsync(cancellationToken))
            if (_queue.Reader.TryRead(out var connection)) return connection;
        return null;
    }

    public ValueTask UnbindAsync(CancellationToken cancellationToken = default)
    {
        _queue.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => UnbindAsync();

    public async Task ServeAsync(HttpContext outer, VerifiedChannel verified)
    {
        var connection = new UpgradedConnection(outer, verified);
        if (!_queue.Writer.TryWrite(connection))
        {
            await connection.DisposeAsync();
            return;
        }

        using var abort = outer.RequestAborted.Register(static state => ((UpgradedConnection)state!).Abort(), connection);
        await connection.Completed;
    }

    /// <summary>Each upgrade gets its own request pipeline and lifetime, independent of the proxy connection pool.</summary>
    private sealed class UpgradedConnection : DefaultConnectionContext
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _closed = new();
        private readonly Lock _lifetime = new();
        private readonly Action _abortOuter;
        private Task? _cancellation;

        internal UpgradedConnection(HttpContext outer, VerifiedChannel channel)
        {
            _abortOuter = outer.Abort;
            ConnectionClosed = _closed.Token;
            Transport = new TransportPipe(channel.Stream);
            Features.Set(new TransportEntry(EntryKind.Verified, channel.Origin));
            if (outer.Connection.RemoteIpAddress is { } remote)
                RemoteEndPoint = new IPEndPoint(remote, outer.Connection.RemotePort);
            if (outer.Connection.LocalIpAddress is { } local)
                LocalEndPoint = new IPEndPoint(local, outer.Connection.LocalPort);
        }

        internal Task Completed => _completion.Task;

        public override void Abort(ConnectionAbortedException abortReason)
        {
            // The outer request owns the stream. Complete cancellation before either lifetime can be disposed.
            lock (_lifetime)
            {
                if (_cancellation is not null) return;
                _cancellation = _closed.CancelAsync();
                _abortOuter();
            }
        }

        public override async ValueTask DisposeAsync()
        {
            Task cancelled;
            lock (_lifetime) cancelled = _cancellation ??= _closed.CancelAsync();
            try
            {
                await cancelled;
                try { await Transport.Output.CompleteAsync(); }
                finally { await Transport.Input.CompleteAsync(); }
            }
            finally
            {
                _closed.Dispose();
                try { await base.DisposeAsync(); }
                finally { _completion.TrySetResult(); }
            }
        }
    }
}
