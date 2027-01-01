using System.Buffers.Binary;
using SkiaSharp;

namespace Rokat.Infrastructure.Operations;

/// <summary>Wraps independently encoded, opaque square frames in a bounded, looping WebP container.</summary>
internal sealed class ServerIconWebpWriter : IDisposable
{
    // https://developers.google.com/speed/webp/docs/riff_container
    private readonly MemoryStream _output = new();
    private readonly BinaryWriter _writer;
    private readonly int _size;

    internal ServerIconWebpWriter(int size)
    {
        _size = size;
        _writer = new BinaryWriter(_output);
        _writer.Write("RIFF"u8);
        _writer.Write(0); // Patched after the final frame.
        _writer.Write("WEBPVP8X"u8);
        _writer.Write(10);
        _writer.Write(2); // Animation flag and three reserved bytes.
        WriteSize();
        _writer.Write("ANIM"u8);
        _writer.Write(6);
        _writer.Write(0xff000000u); // Opaque black matte.
        _writer.Write((ushort)0); // Infinite loop.
    }

    internal bool TryAppend(SKBitmap pixels, int duration)
    {
        using var data = pixels.Encode(SKEncodedImageFormat.Webp, 80)
            ?? throw new ArgumentException("Cannot encode server icon frame.");
        var still = data.AsSpan();
        if (still.Length < 20 || !still.StartsWith("RIFF"u8) || !still[8..].StartsWith("WEBPVP8 "u8))
            throw new ArgumentException("Expected a simple opaque WebP frame.");
        var chunk = still[12..]; // Only the VP8 chunk belongs inside ANMF.
        if (_output.Length + 24 + chunk.Length > ServerAppearanceLimits.BannerStoredBytes) return false;
        _writer.Write("ANMF"u8);
        _writer.Write(16 + chunk.Length);
        WriteUInt24(0); // X
        WriteUInt24(0); // Y
        WriteSize();
        WriteUInt24(Math.Clamp(duration, 0, 0xffffff));
        _writer.Write((byte)2); // Each decoded frame replaces the whole canvas.
        _writer.Write(chunk);
        return true;
    }

    private void WriteSize()
    {
        WriteUInt24(_size - 1);
        WriteUInt24(_size - 1);
    }

    private void WriteUInt24(int value)
    {
        _writer.Write((ushort)value);
        _writer.Write((byte)(value >> 16));
    }

    internal byte[] Finish()
    {
        var bytes = _output.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), bytes.Length - 8);
        return bytes;
    }

    public void Dispose() => _writer.Dispose();
}
