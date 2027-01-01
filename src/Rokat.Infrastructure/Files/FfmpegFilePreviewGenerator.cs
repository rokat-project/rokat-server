using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rokat.Application.Files;
using SkiaSharp;
using static Rokat.Infrastructure.Files.FilePreviewProcess;

namespace Rokat.Infrastructure.Files;

/// <summary>Uses bounded FFmpeg jobs for static thumbnails and optimized animations, passing small animations through unchanged.</summary>
public sealed class FfmpegFilePreviewGenerator(string ffmpegPath = "ffmpeg", string ffprobePath = "ffprobe")
    : IFilePreviewGenerator, IDisposable
{
    private const string Formats =
        "png_pipe,apng,jpeg_pipe,webp_pipe,webp_anim,bmp_pipe,gif,mov,matroska,webm,avi,ogg,mpeg,mpegts";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _nextStart;
    private bool _animationToolsChecked;

    public async Task<FileMediaInfo?> InspectAsync(Stream source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var input = SourcePath(source);
        // Read image metadata once, without allocating pixels or spawning FFprobe for ordinary images.
        var image = await Task.Run(() =>
        {
            using var header = File.OpenRead(input);
            using var codec = SKCodec.Create(header);
            if (codec is not
                {
                    EncodedFormat: SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg or
                    SKEncodedImageFormat.Webp or SKEncodedImageFormat.Gif or SKEncodedImageFormat.Bmp
                }) return null;
            var width = codec.Info.Width;
            var height = codec.Info.Height;
            if (width <= 0 || height <= 0 || (long)width * height > FilePreviewLimits.MaximumSourcePixels)
                throw new FilePreviewDecodeException("The image exceeds the 64 megapixel source limit.");
            var animated = codec.EncodedFormat switch
            {
                SKEncodedImageFormat.Gif => true,
                SKEncodedImageFormat.Webp => codec.FrameCount > 1,
                _ => false
            };
            if (animated && codec.FrameCount > FilePreviewLimits.MaximumAnimationFrames)
                throw new FilePreviewDecodeException("The animation exceeds the frame count limit.");
            var type = codec.EncodedFormat switch
            {
                SKEncodedImageFormat.Gif => "image/gif",
                SKEncodedImageFormat.Webp => "image/webp",
                SKEncodedImageFormat.Jpeg => "image/jpeg",
                SKEncodedImageFormat.Bmp => "image/bmp",
                _ => "image/png"
            };
            var optimize = animated && (source.Length > FilePreviewLimits.DirectAnimationBytes ||
                                        width > FilePreviewLimits.DirectAnimationWidth ||
                                        height > FilePreviewLimits.DirectAnimationHeight);
            // Skia reports repeats after the first pass; WebP stores the total number of passes (0 = infinite).
            var loops = codec.RepetitionCount < 0 ? 0 : checked(codec.RepetitionCount + 1);
            return new FileMediaInfo(width, height, type, animated, optimize, loops);
        }, cancellationToken).ConfigureAwait(false);
        if (image is not null) return image;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            var probeArguments = InputArguments();
            probeArguments.AddRange([
                "-select_streams", "V:0", "-show_entries", "stream=width,height", "-of", "json", "-i", input
            ]);
            var probe = await RunAsync(ffprobePath, probeArguments, 16 * 1024, deadline.Token).ConfigureAwait(false);
            if (probe.ExitCode != 0)
                throw new FilePreviewDecodeException("FFprobe could not read a supported image or video.");
            var metadata = JsonSerializer.Deserialize<FFprobeAnalysis>(probe.Output);
            var stream = metadata?.Streams?.FirstOrDefault();
            if (stream is null) return null;
            var width = stream.Width ?? 0;
            var height = stream.Height ?? 0;
            if (width <= 0 || height <= 0 ||
                (long)width * height > FilePreviewLimits.MaximumSourcePixels) return null;
            return new FileMediaInfo(width, height, "image/png");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new FilePreviewDecodeException("Media inspection exceeded its deadline.", true);
        }
        catch (JsonException)
        {
            throw new FilePreviewDecodeException("FFprobe returned invalid image metadata.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<GeneratedFilePreview?> GenerateAsync(Stream source, FileMediaInfo media, int maximumBytes,
        CancellationToken cancellationToken = default)
    {
        var input = SourcePath(source);
        if (media is { IsAnimated: true, RequiresOptimization: false })
            return new GeneratedFilePreview([], media.Width, media.Height, media.ContentType, true, true);
        if (maximumBytes <= 0 || maximumBytes > media.OutputBudget)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var started = Environment.TickCount64;
        try
        {
            var delay = _nextStart - Environment.TickCount64;
            if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay), cancellationToken).ConfigureAwait(false);
            started = Environment.TickCount64;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(media.IsAnimated ? 120 : 20));
            if (media.IsAnimated)
                return await EncodeAnimationAsync(input, source.Length, media, maximumBytes, deadline.Token)
                    .ConfigureAwait(false);

            return await EncodeStaticAsync(input, media, maximumBytes, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new FilePreviewDecodeException("Display processing exceeded its deadline.", true);
        }
        finally
        {
            // A backlog cannot start an unlimited burst of short-lived decoder processes.
            _nextStart = Environment.TickCount64 + Math.Clamp((Environment.TickCount64 - started) / 2, 25, 1000);
            _gate.Release();
        }
    }

    private async Task<GeneratedFilePreview> EncodeStaticAsync(string input, FileMediaInfo media, int maximumBytes,
        CancellationToken token)
    {
        var edge = Math.Min(GeneratedFilePreview.MaximumDimension, Math.Max(media.Width, media.Height));
        byte[]? encodedInput = null;
        while (true)
        {
            var arguments = InputArguments();
            arguments.AddRange([
                "-nostdin", "-xerror", "-err_detect", "explode", "-i", encodedInput is null ? input : "pipe:0",
                "-map", "0:V:0", "-an", "-sn", "-dn", "-frames:v", "1", "-threads", "1",
                "-filter_threads", "1", "-filter_complex_threads", "1", "-vf",
                $@"scale=w=min(iw\,{edge}):h=min(ih\,{edge}):force_original_aspect_ratio=decrease,setsar=1",
                "-pix_fmt", "rgba", "-c:v", "png", "-compression_level", "1", "-f", "image2pipe", "pipe:1"
            ]);
            // 1600x1600 RGBA plus worst-case PNG overhead fits within this transient RAM bound.
            // Storage remains reserved only for the final derivative. Retry from the small PNG,
            // never by decoding the potentially 64 MP original a second time.
            var (exitCode, bytes) = await RunAsync(ffmpegPath, arguments, 12 * 1024 * 1024, token, encodedInput)
                .ConfigureAwait(false);
            if (exitCode != 0)
                throw new FilePreviewDecodeException(
                    "FFmpeg could not decode the first frame within its resource limits.");
            if (bytes.Length < 33 ||
                !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
                !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8))
                throw new FilePreviewDecodeException("FFmpeg did not produce a complete PNG preview.");
            var width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
            var height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
            if (width <= 0 || height <= 0 || Math.Max(width, height) > GeneratedFilePreview.MaximumDimension)
                throw new FilePreviewDecodeException("FFmpeg exceeded the preview dimensions.");
            if (bytes.Length <= maximumBytes) return new GeneratedFilePreview(bytes, width, height);
            // Quota pressure must defer the full-quality asset rather than lower its resolution.
            if (maximumBytes < GeneratedFilePreview.MaximumBytes)
                throw new FilePreviewBudgetException(Math.Min(bytes.Length, GeneratedFilePreview.MaximumBytes));
            if (edge <= 1) throw new FilePreviewBudgetException(bytes.Length);
            edge = Math.Max(1,
                Math.Min(edge - 1,
                    (int)Math.Floor(Math.Max(width, height) * Math.Sqrt(maximumBytes / (double)bytes.Length) * 0.97)));
            encodedInput = bytes;
        }
    }

    private async Task<GeneratedFilePreview> EncodeAnimationAsync(string input, long originalLength,
        FileMediaInfo media,
        int maximumBytes, CancellationToken token)
    {
        if (!_animationToolsChecked)
        {
            var decoders = await RunAsync(ffmpegPath, ["-hide_banner", "-decoders"], 256 * 1024, token)
                .ConfigureAwait(false);
            var encoders = await RunAsync(ffmpegPath, ["-hide_banner", "-encoders"], 256 * 1024, token)
                .ConfigureAwait(false);
            if (decoders.ExitCode != 0 || encoders.ExitCode != 0 ||
                !Encoding.UTF8.GetString(decoders.Output).Contains("webp_anim", StringComparison.Ordinal) ||
                !Encoding.UTF8.GetString(encoders.Output).Contains("libwebp_anim", StringComparison.Ordinal))
                throw new FilePreviewInfrastructureException(
                    "Animation optimization requires FFmpeg 9 or newer with webp_anim decoding and libwebp_anim encoding.");
            _animationToolsChecked = true;
        }

        var scale = Math.Min(1d, Math.Min(FilePreviewLimits.AnimationWidth / (double)media.Width,
            FilePreviewLimits.AnimationHeight / (double)media.Height));
        var width = Math.Max(1, (int)Math.Floor(media.Width * scale));
        var height = Math.Max(1, (int)Math.Floor(media.Height * scale));
        var maximumFps =
            FilePreviewLimits.MaximumAnimationFramesPerSecond.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
        var args = InputArguments();
        args.AddRange([
            "-nostdin", "-ignore_loop", "1", "-min_delay", "0", "-i", input, "-map", "0:v:0", "-an", "-sn", "-dn",
            "-threads", "1", "-filter_threads", "1", "-filter_complex_threads", "1",
            // FFmpeg 9 rejects -fpsmax together with VFR. Select existing timestamps instead:
            // low-rate sources retain every frame, while faster sources never gain duplicates.
            "-vf",
            $"select=isnan(prev_selected_t)+gte(t-prev_selected_t\\,1/{maximumFps}),scale={width}:{height},setsar=1",
            "-fps_mode", "vfr",
            "-enc_time_base", "1:1000", "-c:v", "libwebp_anim", "-pix_fmt", "bgra", "-quality", "80",
            "-compression_level", "2", "-loop",
            media.LoopCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-f", "webp", "pipe:1"
        ]);
        (int ExitCode, byte[] Output) result;
        try
        {
            result = await RunAsync(ffmpegPath, args, maximumBytes, token).ConfigureAwait(false);
        }
        catch (FilePreviewBudgetException) when (maximumBytes < FilePreviewLimits.MaximumAnimationBytes)
        {
            throw new FilePreviewBudgetException(FilePreviewLimits.MaximumAnimationBytes);
        }

        if (result.ExitCode != 0 || result.Output.Length < 20 || !result.Output.AsSpan(0, 4).SequenceEqual("RIFF"u8) ||
            !result.Output.AsSpan(8, 4).SequenceEqual("WEBP"u8))
            throw new FilePreviewDecodeException(
                "FFmpeg could not encode the complete animation. FFmpeg 9 with libwebp_anim is required.");
        var dimensionsRequireOptimization = media.Width > FilePreviewLimits.DirectAnimationWidth ||
                                            media.Height > FilePreviewLimits.DirectAnimationHeight;
        if (!dimensionsRequireOptimization && originalLength <= FilePreviewLimits.MaximumAnimationBytes &&
            result.Output.LongLength >= originalLength)
            return new GeneratedFilePreview([], media.Width, media.Height, media.ContentType, true, true);
        return new GeneratedFilePreview(result.Output, width, height, "image/webp", true);
    }

    private static string SourcePath(Stream source)
    {
        return source is FileStream { CanSeek: true } file
            ? Path.GetFullPath(file.Name)
            : throw new InvalidOperationException("Media processing requires a local immutable file stream.");
    }

    private static List<string> InputArguments()
    {
        return
        [
            "-hide_banner", "-v", "error", "-max_alloc", "268435456",
            "-threads", "1", "-max_pixels", "64000000", "-probesize", "1048576", "-analyzeduration", "2000000",
            "-max_streams", "16", "-protocol_whitelist", "file,pipe", "-format_whitelist", Formats
        ];
    }

    private sealed class FFprobeAnalysis
    {
        [JsonPropertyName("streams")]
        public List<FFprobeStream>? Streams { get; init; }
    }

    private sealed class FFprobeStream
    {
        [JsonPropertyName("width")]
        public int? Width { get; init; }

        [JsonPropertyName("height")]
        public int? Height { get; init; }
    }

    public void Dispose()
    {
        _gate.Dispose();
    }
}
