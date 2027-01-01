namespace Rokat.Infrastructure.Files;

/// <summary>Bounds archive header I/O and observes request cancellation even when a decoder uses synchronous reads.</summary>
internal sealed class ArchivePreviewStream(Stream source, CancellationToken lifetime) : Stream
{
    private long _remaining = 64L * 1024 * 1024;
    private int _operations;
    public override bool CanRead => source.CanRead;
    public override bool CanSeek => source.CanSeek;
    public override bool CanWrite => false;
    public override long Length => source.Length;

    public override long Position
    {
        get => source.Position;
        set
        {
            Check();
            source.Position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        Check();
        var read = source.Read(buffer[..(int)Math.Min(buffer.Length, _remaining)]);
        _remaining -= read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Check();
        using var linked = cancellationToken.CanBeCanceled && cancellationToken != lifetime
            ? CancellationTokenSource.CreateLinkedTokenSource(lifetime, cancellationToken)
            : null;
        var read = await source.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], linked?.Token ?? lifetime)
            .ConfigureAwait(false);
        _remaining -= read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Check();
        return source.Seek(offset, origin);
    }

    private void Check()
    {
        lifetime.ThrowIfCancellationRequested();
        if (_remaining <= 0 || ++_operations > 2_000_000)
            throw new InvalidDataException("Archive headers exceed the preview resource budget.");
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value)
    {
        throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException();
    }
}
