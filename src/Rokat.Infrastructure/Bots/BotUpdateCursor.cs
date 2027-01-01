using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;

namespace Rokat.Infrastructure.Bots;

/// <summary>Keeps small checkpoints in their original format and compresses larger subscriptions within the wire limit.</summary>
internal static class BotUpdateCursor
{
    private const int MaximumEncoded = 131072;
    private const int MaximumBytes = MaximumEncoded / 4 * 3;
    private const int MaximumPositions = 8192;
    private const int MaximumDecoded = 1024 * 1024;
    private const int HeaderSize = 8;
    private static ReadOnlySpan<byte> Magic => "RBC1"u8;

    public static Dictionary<string, long> Decode(string? cursor, JsonSerializerOptions json)
    {
        if (string.IsNullOrEmpty(cursor)) return [];
        if (cursor.Length > MaximumEncoded) throw new FormatException();
        var bytes = Convert.FromBase64String(cursor);
        if (bytes.AsSpan().StartsWith(Magic))
        {
            if (bytes.Length <= HeaderSize) throw new FormatException();
            var length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(Magic.Length));
            if (length is <= 0 or > MaximumDecoded) throw new FormatException();
            var decoded = new byte[length];
            using var decoder = new BrotliDecoder();
            var status = decoder.Decompress(bytes.AsSpan(HeaderSize), decoded, out var consumed, out var written);
            if (status != OperationStatus.Done || consumed != bytes.Length - HeaderSize || written != length)
                throw new FormatException();
            bytes = decoded;
        }

        var positions = JsonSerializer.Deserialize<Dictionary<string, long>>(bytes, json) ?? [];
        if (positions.Count > MaximumPositions || positions.Values.Any(value => value < 0))
            throw new FormatException();
        return positions;
    }

    public static string? TryEncode(Dictionary<string, long> positions, JsonSerializerOptions json)
    {
        if (positions.Count > MaximumPositions) return null;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(positions, json);
        switch (bytes.Length)
        {
            case <= MaximumBytes:
                return Convert.ToBase64String(bytes);
            case > MaximumDecoded:
                return null;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(MaximumBytes);
        try
        {
            Magic.CopyTo(buffer);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(Magic.Length), bytes.Length);
            return BrotliEncoder.TryCompress(bytes, buffer.AsSpan(HeaderSize, MaximumBytes - HeaderSize),
                out var size, quality: 1, window: 20)
                ? Convert.ToBase64String(buffer, 0, HeaderSize + size)
                : null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
