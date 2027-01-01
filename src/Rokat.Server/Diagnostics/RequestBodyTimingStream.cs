using System.Diagnostics;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Server.Diagnostics;

/// <summary>Measures consumed body bytes and read wait time without retaining payloads or owning the underlying HTTP stream.</summary>
internal sealed class RequestBodyTimingStream(Stream inner, RequestOperationTiming timing) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position;
        set => inner.Position = value;
    }

    public override void Flush()
    {
        inner.Flush();
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        return inner.Seek(offset, origin);
    }

    public override void SetLength(long value)
    {
        throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var started = Stopwatch.GetTimestamp();
        var read = 0;
        try
        {
            read = inner.Read(buffer, offset, count);
            return read;
        }
        finally
        {
            timing.BodyRead(Stopwatch.GetElapsedTime(started), read);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var read = 0;
        try
        {
            read = await inner.ReadAsync(buffer, cancellationToken);
            return read;
        }
        finally
        {
            timing.BodyRead(Stopwatch.GetElapsedTime(started), read);
        }
    }
}
