namespace Rokat.Server.Security;

/// <summary>Validates API request identifiers and enforces request body byte limits.</summary>
public static class ApiRequestReader
{
    public const long MaximumBodyBytes = 64 * 1024;

    internal static void RequireRequestId(HttpContext context, Guid requestId)
    {
        if (requestId == Guid.Empty) throw new ArgumentException("RequestId is required.");
        ApiProblemResults.SetRequestId(context, requestId);
    }

    internal static Stream LimitBody(Stream body, long maximumBytes)
    {
        return new BoundedRequestBodyStream(body, maximumBytes);
    }

    /// <summary>Counts a request stream and rejects payloads beyond the JSON binding limit.</summary>
    private sealed class BoundedRequestBodyStream(Stream inner, long maximumBytes) : Stream
    {
        private long _totalBytes;
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => Position;

        public override long Position
        {
            get => _totalBytes;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
            throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer);
            Add(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            Add(read);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken)
        {
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        private void Add(int count)
        {
            _totalBytes += count;
            if (_totalBytes > maximumBytes)
                throw new ArgumentException("The request body is too large.");
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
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
}
