using Microsoft.Extensions.Logging;
using Rokat.Application.Security;
using Rokat.Infrastructure.Files;
using SkiaSharp;

namespace Rokat.Infrastructure.Security;

public sealed record StoredAvatar(string Key, string ContentType, long Size);

/// <summary>Validates bounded profile images, preserves animation and manages immutable media files.</summary>
public sealed class AvatarFileStorage : IDisposable
{
    private static readonly long SizeFailureLogInterval = System.Diagnostics.Stopwatch.Frequency * 60;
    private readonly ILogger<AvatarFileStorage>? _logger;
    private long _nextSizeFailureLogAt;

    /// <summary>Reads only the size of one known profile asset without exposing or following arbitrary paths.</summary>
    public long GetSize(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || Path.GetFileName(key) != key) return 0;
        try
        {
            var file = new FileInfo(Path.Combine(RootPath, key));
            return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 ? file.Length : 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogSizeFailureWhenDue(exception);
            return 0;
        }
    }

    private const int MaximumBytes = AvatarConstants.MaximumUploadBytes;
    private const int MaximumDimension = AvatarConstants.MaximumDimension;
    private const long MaximumPixels = 16_000_000;
    private const int MaximumNonGifEmojiFrames = 300;
    internal string RootPath { get; }
    private readonly Lock _temporaryGate = new();
    private readonly HashSet<string> _temporaryWrites = new(StringComparer.Ordinal);
    private readonly TemporaryFileCleanup _temporaryCleanup;

    public AvatarFileStorage(string rootPath, ILogger<AvatarFileStorage>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        _logger = logger;
        RootPath = Path.GetFullPath(rootPath);
        Directory.CreateDirectory(RootPath);
        _temporaryCleanup = new TemporaryFileCleanup(RootPath, "*.upload", IsTemporaryName);
    }

    private void LogSizeFailureWhenDue(Exception exception)
    {
        if (_logger is null) return;
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            var next = Volatile.Read(ref _nextSizeFailureLogAt);
            if (now < next) return;
            if (Interlocked.CompareExchange(ref _nextSizeFailureLogAt, now + SizeFailureLogInterval, next) == next)
                break;
        }

        _logger.LogWarning(
            "Avatar storage size lookup failed. RequestId={RequestId} Operation={Operation} FailureCode={FailureCode} ErrorType={ErrorType} HResult={HResult}",
            string.Empty, "AvatarSizeLookup", "AvatarStorageReadFailed", exception.GetType().Name,
            exception.HResult);
    }

    /// <summary>Removes expired interrupted image writes while excluding current upload owners.</summary>
    public int CleanupTemporaryFiles(DateTimeOffset cutoff)
    {
        lock (_temporaryGate)
        {
            return _temporaryCleanup.DeleteOld(cutoff, name => !_temporaryWrites.Contains(name));
        }
    }

    public void Dispose()
    {
        _temporaryCleanup.Dispose();
    }

    public Task<StoredAvatar> WriteAsync(ReadOnlyMemory<byte> data, string contentType,
        CancellationToken cancellationToken = default)
    {
        return WriteImageAsync(data, contentType, false, cancellationToken);
    }

    public Task<StoredAvatar> WriteBannerAsync(ReadOnlyMemory<byte> data, string contentType,
        CancellationToken cancellationToken = default)
    {
        return WriteImageAsync(data, contentType, true, cancellationToken);
    }

    /// <summary>Reuses the bounded profile decoder to verify local emoji without resizing oversized input or accepting JPEG.</summary>
    internal static Task<(byte[] Content, string ContentType, int Width, int Height, bool Animated)>
        PrepareEmojiAsync(
            ReadOnlyMemory<byte> data, CancellationToken ct)
        => PrepareEmojiAsync(data, ServerEmojiLimits.GifQueueTimeout, ServerEmojiLimits.GifProcessingTimeout, ct);

    /// <summary>Validates GIF complexity before creating a native codec; deadlines cover queueing and processing separately.</summary>
    internal static async Task<(byte[] Content, string ContentType, int Width, int Height, bool Animated)>
        PrepareEmojiAsync(ReadOnlyMemory<byte> data, TimeSpan queueTimeout, TimeSpan processingTimeout,
            CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (data.Length is <= 0 or > ServerEmojiLimits.MaximumUploadBytes) throw TooLarge();
        if (ServerEmojiGifBudget.IsGif(data.Span))
            return await PrepareGifEmojiAsync(data, queueTimeout, processingTimeout, ct);

        using var processing = await ProfileImageProcessingGate.EnterImageAsync(ct);
        return await Task.Run(() =>
        {
            using var encoded = SKData.CreateCopy(data.Span);
            using var codec = SKCodec.Create(encoded) ?? throw Unsupported();
            if (codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Webp))
                throw Unsupported();
            if (codec.Info.Width is <= 0 or > ServerEmojiLimits.MaximumDimension ||
                codec.Info.Height is <= 0 or > ServerEmojiLimits.MaximumDimension ||
                codec.FrameCount > MaximumNonGifEmojiFrames) throw TooLarge();
            var prepared = Prepare(data, codec.EncodedFormat, false, ServerEmojiLimits.MaximumUploadBytes, ct,
                ServerEmojiLimits.MaximumDimension * ServerEmojiLimits.MaximumDimension);
            return (prepared.Bytes, prepared.ContentType, codec.Info.Width, codec.Info.Height, codec.FrameCount > 1);
        }, ct);
    }

    private static async Task<(byte[] Content, string ContentType, int Width, int Height, bool Animated)>
        PrepareGifEmojiAsync(ReadOnlyMemory<byte> data, TimeSpan queueTimeout, TimeSpan processingTimeout,
            CancellationToken ct)
    {
        var inspected = ServerEmojiGifBudget.Inspect(data.Span, ct);
        ct.ThrowIfCancellationRequested();
        switch (inspected.Failure)
        {
            case ServerEmojiGifFailure.None:
                break;
            case ServerEmojiGifFailure.FileSize:
            case ServerEmojiGifFailure.Dimensions:
                throw TooLarge();
            case ServerEmojiGifFailure.Complexity:
                throw EmojiTooComplex();
            default:
                throw Unsupported();
        }

        IDisposable? heavy = null;
        IDisposable? processing = null;
        try
        {
            using (var queueDeadline = StartDeadline(queueTimeout, ct))
            {
                try
                {
                    if (inspected.WorkUnits >= ServerEmojiLimits.GifHeavyWorkThreshold)
                        heavy = await ProfileImageProcessingGate.EnterHeavyEmojiAsync(queueDeadline.Token);
                    processing = await ProfileImageProcessingGate.EnterImageAsync(queueDeadline.Token);
                    queueDeadline.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    ct.ThrowIfCancellationRequested();
                    throw new ProfileException("Emoji image processing is busy. Try again later.",
                        ApiErrorCodes.ServerEmojiProcessingBusy);
                }
            }

            using var deadline = StartDeadline(processingTimeout, ct);
            try
            {
                // Keep both leases until the native worker actually returns, even after cancellation.
                var result = await Task.Run(() =>
                {
                    var token = deadline.Token;
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        using var encoded = SKData.CreateCopy(data.Span);
                        using var codec = SKCodec.Create(encoded);
                        token.ThrowIfCancellationRequested();
                        if (codec is null || codec.EncodedFormat != SKEncodedImageFormat.Gif ||
                            codec.Info.Width != inspected.Width || codec.Info.Height != inspected.Height)
                            throw Unsupported();
                        var frames = Math.Max(1, codec.FrameCount);
                        token.ThrowIfCancellationRequested();
                        if (frames != inspected.FrameCount) throw Unsupported();

                        var info = new SKImageInfo(inspected.Width, inspected.Height, SKColorType.Bgra8888,
                            SKAlphaType.Premul);
                        using var bitmap = new SKBitmap(info);
                        DecodeFrames(codec, bitmap, frames, token, inspected.WorkUnits);
                        token.ThrowIfCancellationRequested();
                        return (data.ToArray(), "image/gif", inspected.Width, inspected.Height, frames > 1);
                    }
                    catch (ProfileException)
                    {
                        token.ThrowIfCancellationRequested();
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        token.ThrowIfCancellationRequested();
                        throw new ProfileException("Profile image cannot be decoded.",
                            "AvatarTypeUnsupported", exception);
                    }
                }, deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                ct.ThrowIfCancellationRequested();
                throw EmojiTooComplex();
            }
        }
        finally
        {
            processing?.Dispose();
            heavy?.Dispose();
        }
    }

    private static CancellationTokenSource StartDeadline(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // A zero duration has already expired, rather than waiting for an asynchronous timer callback.
        if (timeout == TimeSpan.Zero) deadline.Cancel();
        else deadline.CancelAfter(timeout);
        return deadline;
    }

    private static ProfileException EmojiTooComplex()
    {
        return new ProfileException("Emoji animation exceeds the decoding work or processing time limit.",
            ApiErrorCodes.ServerEmojiAnimationTooComplex);
    }

    /// <summary>Validates a server cover source and normalizes static media with the shared bounded banner decoder.</summary>
    internal static async Task<(byte[] Content, string ContentType)> PrepareBannerAsync(ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken)
    {
        if (data.Length is 0 or > ProfileConstants.MaximumBannerUploadBytes) throw TooLarge();
        using var processing = await ProfileImageProcessingGate.EnterImageAsync(cancellationToken);
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var encoded = SKData.CreateCopy(data.Span);
            using var codec = SKCodec.Create(encoded) ?? throw Unsupported();
            if (codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg or
                SKEncodedImageFormat.Webp or SKEncodedImageFormat.Gif)) throw Unsupported();
            if (codec.Info.Width > 8192 || codec.Info.Height > 8192) throw TooLarge();
            var prepared = Prepare(data, codec.EncodedFormat, true, ProfileConstants.MaximumBannerUploadBytes,
                cancellationToken, ProfileConstants.MaximumDecodedFrameBytes / 4);
            return (prepared.Bytes, prepared.ContentType);
        }, cancellationToken);
    }

    private async Task<StoredAvatar> WriteImageAsync(ReadOnlyMemory<byte> data, string contentType, bool banner,
        CancellationToken cancellationToken)
    {
        var maximumBytes = banner ? ProfileConstants.MaximumBannerUploadBytes : MaximumBytes;
        if (data.Length == 0 || data.Length > maximumBytes) throw TooLarge();
        var format = contentType?.ToLowerInvariant() switch
        {
            "image/png" => SKEncodedImageFormat.Png,
            "image/jpeg" => SKEncodedImageFormat.Jpeg,
            "image/webp" => SKEncodedImageFormat.Webp,
            "image/gif" => SKEncodedImageFormat.Gif,
            _ => throw Unsupported()
        };
        using var processing = await ProfileImageProcessingGate.EnterImageAsync(cancellationToken);
        var prepared = await Task.Run(() => Prepare(data, format, banner, maximumBytes, cancellationToken),
            cancellationToken);
        var key = $"{Guid.NewGuid():N}{prepared.Extension}";
        var destination = Path.Combine(RootPath, key);
        var temporary = destination + ".upload";
        lock (_temporaryGate)
        {
            _temporaryWrites.Add(Path.GetFileName(temporary));
        }

        try
        {
            await File.WriteAllBytesAsync(temporary, prepared.Bytes, cancellationToken);
            File.Move(temporary, destination);
            return new StoredAvatar(key, prepared.ContentType, prepared.Bytes.LongLength);
        }
        finally
        {
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            finally
            {
                lock (_temporaryGate)
                {
                    _temporaryWrites.Remove(Path.GetFileName(temporary));
                }
            }
        }
    }

    private static PreparedImage Prepare(ReadOnlyMemory<byte> data, SKEncodedImageFormat format, bool banner,
        int maximumBytes, CancellationToken ct, long maximumPixels = MaximumPixels)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            using var encoded = SKData.CreateCopy(data.Span);
            using var codec = SKCodec.Create(encoded) ?? throw Unsupported();
            var width = codec.Info.Width;
            var height = codec.Info.Height;
            if (codec.EncodedFormat != format || width <= 0 || height <= 0) throw Unsupported();
            var pixels = (long)width * height;
            var frames = Math.Max(1, codec.FrameCount);
            if (pixels > maximumPixels || pixels * 4 > ProfileConstants.MaximumDecodedFrameBytes) throw TooLarge();
            var maxWidth = banner ? ProfileConstants.MaximumBannerWidth : MaximumDimension;
            var maxHeight = banner ? ProfileConstants.MaximumBannerHeight : MaximumDimension;
            var animated = frames > 1 || format == SKEncodedImageFormat.Gif;
            if (animated && (width > maxWidth || height > maxHeight)) throw TooLarge();
            if (frames > 1 && format is not (SKEncodedImageFormat.Gif or SKEncodedImageFormat.Webp))
                throw Unsupported();
            ct.ThrowIfCancellationRequested();
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            DecodeFrames(codec, bitmap, frames, ct);

            ct.ThrowIfCancellationRequested();
            if (animated)
                return new PreparedImage(data.ToArray(), format == SKEncodedImageFormat.Gif ? ".gif" : ".webp",
                    format == SKEncodedImageFormat.Gif ? "image/gif" : "image/webp");
            var scale = Math.Min(1d, Math.Min(maxWidth / (double)width, maxHeight / (double)height));
            using var output = width <= maxWidth && height <= maxHeight
                ? bitmap.Copy()
                : bitmap.Resize(new SKImageInfo(Math.Max(1, (int)Math.Round(width * scale)),
                        Math.Max(1, (int)Math.Round(height * scale))),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            if (output is null) throw Unsupported();
            ct.ThrowIfCancellationRequested();
            using var image = SKImage.FromBitmap(output);
            using var png = image.Encode(SKEncodedImageFormat.Png, 100) ?? throw Unsupported();
            ct.ThrowIfCancellationRequested();
            var bytes = png.ToArray();
            return bytes.Length > maximumBytes ? throw TooLarge() : new PreparedImage(bytes, ".png", "image/png");
        }
        catch (ProfileException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new ProfileException("Profile image cannot be decoded.", "AvatarTypeUnsupported", exception);
        }
    }

    /// <summary>Validates sequential frames on reusable canvases. Returns false if the consumer stops early.</summary>
    internal static bool DecodeFrames(SKCodec codec, SKBitmap canvas, int count, CancellationToken ct,
        long? expectedGifWork = null, Func<SKBitmap, int, bool>? consume = null)
    {
        var frames = codec.FrameInfo;
        ct.ThrowIfCancellationRequested();
        if (expectedGifWork is { } expectedWork)
        {
            if (frames.Length != count && (count != 1 || frames.Length != 0)) throw Unsupported();
            var pixels = (long)canvas.Width * canvas.Height;
            var codecWork = count * (pixels + ServerEmojiLimits.GifFrameMetadataWorkUnits);
            foreach (var frame in frames)
            {
                ct.ThrowIfCancellationRequested();
                if (frame.DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious) codecWork += pixels;
            }

            // If the native decoder interprets disposal differently, never do more work than was admitted.
            if (codecWork > expectedWork) throw Unsupported();
        }
        var priorFrame = -1;
        SKBitmap? temporary = null;
        try
        {
            for (var index = 0; index < count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var metadata = index < frames.Length ? frames[index] : default;
                var restorePrevious = metadata.DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious;
                var target = restorePrevious ? temporary ??= new SKBitmap(canvas.Info) : canvas;
                var prior = metadata.RequiredFrame >= 0 && priorFrame >= metadata.RequiredFrame ? priorFrame : -1;
                if (restorePrevious && prior >= 0 && !canvas.CopyTo(target) ||
                    codec.GetPixels(canvas.Info, target.GetPixels(), target.RowBytes,
                        new SKCodecOptions(index, prior)) !=
                    SKCodecResult.Success) throw Unsupported();
                ct.ThrowIfCancellationRequested();
                if (consume is not null && !consume(target, metadata.Duration)) return false;
                if (!restorePrevious) priorFrame = index;
            }
            return true;
        }
        finally
        {
            temporary?.Dispose();
        }
    }

    public async Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default)
    {
        return !ValidKey(key)
            ? null
            : File.Exists(Path.Combine(RootPath, key))
                ? await File.ReadAllBytesAsync(Path.Combine(RootPath, key), cancellationToken)
                : null;
    }

    public void Delete(string key)
    {
        if (ValidKey(key)) File.Delete(Path.Combine(RootPath, key));
    }

    /// <summary>Leaves an unreferenced image for the orphan cleanup worker if post-commit deletion fails.</summary>
    internal void DeleteAfterCommit(string key)
    {
        try
        {
            Delete(key);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning(
                "Deferred cleanup of an unreferenced profile image. Error type: {0}", exception.GetType().Name);
        }
    }

    /// <summary>Streams old immutable files after the publication grace period without retaining a directory snapshot.</summary>
    public IEnumerable<string> EnumerateCleanupCandidates(DateTimeOffset olderThan,
        CancellationToken cancellationToken = default)
    {
        foreach (var path in Directory.EnumerateFiles(RootPath))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if ((name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                 name.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ||
                 name.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)) &&
                File.GetLastWriteTimeUtc(path) < olderThan.UtcDateTime)
                yield return name;
        }
    }

    private static bool ValidKey(string key)
    {
        return !string.IsNullOrWhiteSpace(key) && Path.GetFileName(key) == key;
    }

    private static bool IsTemporaryName(string name)
    {
        if (!name.EndsWith(".upload", StringComparison.Ordinal)) return false;
        var original = name[..^7];
        return original.Length > 32 && Guid.TryParseExact(original.AsSpan(0, 32), "N", out _) &&
               original[32..] is ".png" or ".gif" or ".webp";
    }

    private static ProfileException Unsupported()
    {
        return new ProfileException("Profile image type or content is invalid.", "AvatarTypeUnsupported");
    }

    private static ProfileException TooLarge()
    {
        return new ProfileException("Profile image exceeds file, dimensions or animation limits.", "AvatarTooLarge");
    }

    private sealed record PreparedImage(byte[] Bytes, string Extension, string ContentType);
}
