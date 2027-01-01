using System.Buffers;
using System.Text;
using System.Text.Unicode;
using Rokat.Application.Files;
using SharpCompress.Archives;
using SharpCompress.Common;

namespace Rokat.Infrastructure.Files;

/// <summary>Reads bounded excerpts and streams full content with separate response budgets.</summary>
public sealed class FileContentReader : IFileContentReader, IDisposable
{
    private static readonly UTF8Encoding Utf8WithoutPreamble = new(false);
    private static readonly UnicodeEncoding Utf16LittleEndian = new(false, false);
    private static readonly UnicodeEncoding Utf16BigEndian = new(true, false);
    private static readonly UTF32Encoding Utf32LittleEndian = new(false, false);
    private static readonly UTF32Encoding Utf32BigEndian = new(true, false);

    // Each prepared excerpt is bounded by MaximumExcerptCharacters. Limit the
    // number retained while slow clients consume their responses.
    private readonly SemaphoreSlim _preparedGate = new(32, 32);
    private readonly SemaphoreSlim _excerptGate = new(2, 2);
    private readonly SemaphoreSlim _streamGate = new(2, 2);
    private readonly SemaphoreSlim _archiveGate = new(2, 2);

    public async Task WriteAsync(Func<CancellationToken, Task<Stream>> openSource, string fileName,
        Stream destination, int? maximumLines, CancellationToken cancellationToken)
    {
        if (maximumLines.HasValue)
        {
            await _preparedGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var buffer = new MemoryStream();
                await _excerptGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await WriteCoreAsync(openSource, fileName, buffer, maximumLines, cancellationToken)
                        .ConfigureAwait(false);
                }
                finally
                {
                    _excerptGate.Release();
                }

                // Network backpressure must not occupy a preparation slot.
                await destination.WriteAsync(buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length)),
                    cancellationToken).ConfigureAwait(false);
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _preparedGate.Release();
            }

            return;
        }

        await _streamGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteCoreAsync(openSource, fileName, destination, null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _streamGate.Release();
        }
    }

    private async Task WriteCoreAsync(Func<CancellationToken, Task<Stream>> openSource, string fileName,
        Stream destination, int? maximumLines, CancellationToken cancellationToken)
    {
        // Disposing synchronously flushes the HTTP response even after FlushAsync; Kestrel requires async I/O.
        await using var writer = new StreamWriter(destination, Utf8WithoutPreamble, 16 * 1024, true);
        if (FileContentKinds.IsText(fileName))
        {
            await using var source = await openSource(cancellationToken).ConfigureAwait(false);
            await WriteTextAsync(source, writer, maximumLines, cancellationToken).ConfigureAwait(false);
        }
        else if (FileContentKinds.IsArchive(fileName))
        {
            await using var source = await openSource(cancellationToken).ConfigureAwait(false);
            ArchiveNode root;
            await _archiveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                root = await Task.Run(() => ReadArchive(source, cancellationToken), cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                _archiveGate.Release();
            }

            var written = 0;
            var characters = 0;
            foreach (var line in Lines(root, string.Empty))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (maximumLines is { } limit && written++ >= limit) break;
                if (maximumLines is not null)
                {
                    var remaining = FileContentKinds.MaximumExcerptCharacters - characters;
                    if (remaining <= 0) break;
                    var length = Math.Min(remaining, line.Length);
                    if (length < line.Length && char.IsHighSurrogate(line[length - 1])) length--;
                    await writer.WriteAsync(line.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                    characters += length;
                    if (length < line.Length || FileContentKinds.MaximumExcerptCharacters - characters <
                        writer.NewLine.Length) break;
                    await writer.WriteLineAsync(ReadOnlyMemory<char>.Empty, cancellationToken)
                        .ConfigureAwait(false);
                    characters += writer.NewLine.Length;
                }
                else
                {
                    await writer.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        else
        {
            throw new InvalidDataException("The file has no text preview.");
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _preparedGate.Dispose();
        _excerptGate.Dispose();
        _streamGate.Dispose();
        _archiveGate.Dispose();
    }

    private static ArchiveNode ReadArchive(Stream source, CancellationToken token)
    {
        // Only container headers are inspected: entry streams are never opened or extracted.
        using var input = new ArchivePreviewStream(source, token);
        using var archive = ArchiveFactory.OpenArchive(input);
        if (archive.Type is not (ArchiveType.Zip or ArchiveType.SevenZip or ArchiveType.Rar))
            throw new InvalidDataException("The archive format has no preview.");
        var root = new ArchiveNode();
        var nodes = 0;
        Span<Range> parts = stackalloc Range[64];
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            var path = entry.Key ?? string.Empty;
            var partCount = ReadPathParts(path, parts);
            var node = root;
            for (var index = 0; index < partCount; index++)
            {
                var name = CleanName(path, parts[index]);
                if (!node.Children.TryGetValue(name, out var child))
                {
                    if (++nodes > 100_000)
                        throw new InvalidDataException("Archive structure exceeds the preview resource budget.");
                    node.Children[name] = child = new ArchiveNode();
                }

                node = child;
            }

            node.Size = entry.IsDirectory ? null : entry.Size;
            node.Encrypted = entry.IsEncrypted;
        }

        return root;
    }

    private static int ReadPathParts(string path, Span<Range> parts)
    {
        if (path.Length > 8192)
            throw new InvalidDataException("Archive paths exceed the preview resource budget.");

        var count = 0;
        var index = 0;
        while (index < path.Length)
        {
            while (index < path.Length && IsPathSeparator(path[index])) index++;
            var start = index;
            while (index < path.Length && !IsPathSeparator(path[index])) index++;
            if (start == index) continue;
            if (count == parts.Length)
                throw new InvalidDataException("Archive paths exceed the preview resource budget.");
            parts[count++] = start..index;
        }

        return count;
    }

    private static bool IsPathSeparator(char value) => value is '/' or '\\';

    private static async Task WriteTextAsync(Stream source, StreamWriter writer, int? maximumLines,
        CancellationToken token)
    {
        var buffer = new char[8192];
        var encoding = await DetectEncodingAsync(source, buffer, true, token).ConfigureAwait(false);
        var lines = 0;
        var characters = 0;
        var previousCr = false;
        var detectBom = !source.CanSeek;

        // ASCII has the same representation in UTF-8 and Windows-1251. Stream it
        // immediately, then select an encoding at the first non-ASCII byte.
        if (encoding is null)
        {
            var bytes = new byte[buffer.Length];
            while (true)
            {
                var read = await source.ReadAsync(bytes.AsMemory(), token).ConfigureAwait(false);
                if (read == 0) return;
                var ascii = bytes.AsSpan(0, read).IndexOfAnyInRange((byte)0x80, byte.MaxValue);
                if (ascii < 0) ascii = read;
                Encoding.ASCII.GetChars(bytes.AsSpan(0, ascii), buffer);

                if (await WriteChunkAsync(buffer.AsMemory(0, ascii)).ConfigureAwait(false)) return;
                if (ascii == read) continue;
                // Revisit only the unconsumed part of this buffer.
                source.Position -= read - ascii;
                encoding = await DetectEncodingAsync(source, buffer, false, token).ConfigureAwait(false);
                break;
            }
        }

        using var reader = new StreamReader(source, encoding ?? Encoding.UTF8, detectBom, 16 * 1024, true);
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (read == 0 || await WriteChunkAsync(buffer.AsMemory(0, read)).ConfigureAwait(false)) break;
        }

        async Task<bool> WriteChunkAsync(ReadOnlyMemory<char> chunk)
        {
            if (maximumLines is not { } limit)
            {
                await writer.WriteAsync(chunk, token).ConfigureAwait(false);
                return false;
            }

            var remaining = FileContentKinds.MaximumExcerptCharacters - characters;
            var end = Math.Min(remaining, chunk.Length);
            var text = chunk.Span[..end];
            var offset = previousCr && text is ['\n', ..] ? 1 : 0;
            while (offset < end)
            {
                var next = text[offset..].IndexOfAny('\r', '\n');
                if (next < 0) break;
                offset += next;
                if (++lines >= limit)
                {
                    end = offset;
                    break;
                }

                if (text[offset++] == '\r' && offset < end && text[offset] == '\n') offset++;
            }

            var done = end < chunk.Length || end == remaining;
            if (end == remaining && end > 0 && char.IsHighSurrogate(text[end - 1])) end--;
            if (end > 0) previousCr = text[end - 1] == '\r';
            characters += end;
            await writer.WriteAsync(chunk[..end], token).ConfigureAwait(false);
            return done;
        }
    }

    private static async Task<Encoding?> DetectEncodingAsync(Stream source, Memory<char> scratch, bool initial,
        CancellationToken token)
    {
        if (!source.CanSeek) return Encoding.UTF8;
        var position = source.Position;
        if (initial)
        {
            var header = new byte[4];
            var headerCount = await source.ReadAtLeastAsync(header, header.Length, false, token)
                .ConfigureAwait(false);
            source.Position = position;
            // Check UTF-32 before UTF-16 because the little-endian preambles overlap.
            (Encoding? Encoding, int Length) bom = header.AsSpan(0, headerCount) switch
            {
                [0xff, 0xfe, 0, 0] => (Utf32LittleEndian, 4),
                [0, 0, 0xfe, 0xff] => (Utf32BigEndian, 4),
                [0xff, 0xfe, ..] => (Utf16LittleEndian, 2),
                [0xfe, 0xff, ..] => (Utf16BigEndian, 2),
                [0xef, 0xbb, 0xbf, ..] => (Utf8WithoutPreamble, 3),
                _ => (null, 0)
            };
            if (bom.Encoding is not null)
            {
                source.Position = position + bom.Length;
                return bom.Encoding;
            }

            if (headerCount == 0 || header[0] < 0x80) return null;
        }

        var sample = new byte[4096];
        var count = await source.ReadAtLeastAsync(sample, sample.Length, false, token)
            .ConfigureAwait(false);
        var atEnd = count < sample.Length ||
                    await source.ReadAsync(new byte[1], token).ConfigureAwait(false) == 0;
        source.Position = position;
        // The sample fits in the output buffer even when every byte is ASCII. A partial
        // UTF-8 sequence is valid at the sample boundary, but not at the end of the file.
        var status = Utf8.ToUtf16(sample.AsSpan(0, count), scratch.Span, out _, out _,
            replaceInvalidSequences: false, isFinalBlock: atEnd);
        if (status is OperationStatus.Done or OperationStatus.NeedMoreData) return Utf8WithoutPreamble;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1251);
    }

    private static IEnumerable<string> Lines(ArchiveNode node, string prefix)
    {
        var index = 0;
        foreach (var (name, child) in node.Children)
        {
            var last = ++index == node.Children.Count;
            yield return
                $"{prefix}{(last ? "└─ " : "├─ ")}{name}{(child.Size is { } size ? $"  ({size:N0} B)" : "/")}{(child.Encrypted ? " 🔒" : string.Empty)}";
            foreach (var line in Lines(child, prefix + (last ? "   " : "│  "))) yield return line;
        }
    }

    private static string CleanName(string path, Range part)
    {
        var (start, length) = part.GetOffsetAndLength(path.Length);
        return string.Create(length, (Path: path, Start: start), static (destination, state) =>
        {
            for (var index = 0; index < destination.Length; index++)
            {
                var character = state.Path[state.Start + index];
                destination[index] = char.IsControl(character) ? ' ' : character;
            }
        });
    }

    /// <summary>Groups archive header paths into a sorted display tree without touching the filesystem.</summary>
    private sealed class ArchiveNode
    {
        public SortedDictionary<string, ArchiveNode> Children { get; } = new(StringComparer.Ordinal);
        public long? Size { get; set; }
        public bool Encrypted { get; set; }
    }
}
