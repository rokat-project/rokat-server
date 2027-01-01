using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Files;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Files;

/// <summary>Inspects and fully decodes bounded Ogg Opus uploads using the server's existing FFmpeg tools.</summary>
public sealed class FfmpegVoiceMessageValidator(
    RokatDbContext database,
    IFileBlobStore blobs,
    string ffmpegPath = "ffmpeg",
    string ffprobePath = "ffprobe") : IVoiceMessageValidator
{
    private static readonly SemaphoreSlim Jobs = new(2, 2);
    private const int MaximumSamples = 180 * 48_000;
    private const long MaximumBytes = 5 * 1024 * 1024;

    public async Task<int> ValidateAsync(Guid uploadId, Guid userId, Guid channelId,
        int claimedDurationMilliseconds, CancellationToken cancellationToken)
    {
        if (claimedDurationMilliseconds is <= 0 or > 180_000)
            throw new ArgumentException("Voice messages must last at most 180 seconds.");
        await Jobs.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var source = await OpenSourceAsync(uploadId, userId, channelId, cancellationToken);
            if (source is not FileStream local)
                throw new IOException("The voice source must be a local immutable object.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            var probe = await RunAsync(ffprobePath,
                [
                    "-v", "error", "-max_alloc", "67108864", "-protocol_whitelist", "file", "-format_whitelist", "ogg",
                    "-show_entries", "format=format_name:stream=codec_name,codec_type,channels,sample_rate", "-of",
                    "json", local.Name
                ],
                16_384, true, deadline.Token).ConfigureAwait(false);
            using var metadata = JsonDocument.Parse(probe.Data!);
            var streams = metadata.RootElement.GetProperty("streams");
            if (streams.GetArrayLength() != 1)
                throw new ArgumentException("A voice message must contain exactly one audio stream.");
            var audio = streams[0];
            if (audio.GetProperty("codec_type").GetString() != "audio" ||
                audio.GetProperty("codec_name").GetString() != "opus" ||
                audio.GetProperty("channels").GetInt32() != 1 ||
                audio.GetProperty("sample_rate").GetString() != "48000" ||
                metadata.RootElement.GetProperty("format").GetProperty("format_name").GetString() != "ogg")
                throw new ArgumentException("Voice messages require mono 48 kHz Ogg Opus audio.");
            // Count decoded samples, including the entire source, instead of trusting user-controlled container duration.
            var decoded = await RunAsync(ffmpegPath,
                [
                    "-hide_banner", "-nostdin", "-v", "error", "-xerror", "-max_alloc", "67108864", "-threads", "1",
                    "-protocol_whitelist", "file,pipe", "-format_whitelist", "ogg", "-err_detect", "explode", "-i",
                    local.Name,
                    "-map", "0:a:0", "-vn", "-sn", "-dn", "-ac", "1", "-ar", "48000", "-f", "s16le", "pipe:1"
                ],
                MaximumSamples * 2, false, deadline.Token).ConfigureAwait(false);
            if (decoded.Length < 96 || decoded.Length % 2 != 0)
                throw new ArgumentException("The voice message contains no valid audio.");
            var duration = checked((int)Math.Ceiling(decoded.Length * 1000d / (48_000 * 2)));
            if (duration > 180_000 || Math.Abs(duration - claimedDurationMilliseconds) > 1000)
                throw new ArgumentException("The voice message duration is invalid.");
            return duration;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ArgumentException("Voice message decoding exceeded its time limit.");
        }
        catch (JsonException)
        {
            throw new ArgumentException("The voice message metadata is invalid.");
        }
        catch (KeyNotFoundException)
        {
            throw new ArgumentException("The voice message metadata is incomplete.");
        }
        finally
        {
            Jobs.Release();
        }
    }

    private async Task<Stream> OpenSourceAsync(Guid uploadId, Guid userId, Guid channelId,
        CancellationToken cancellationToken)
    {
        var upload = await database.FileUploads.AsNoTracking()
            .SingleOrDefaultAsync(x => x.UploadId == uploadId, cancellationToken);
        if (upload is null || upload.UserId != userId || upload.ChannelId != channelId ||
            upload.Purpose != FileUploadPurpose.VoiceMessage || upload.State != FileUploadState.Completed ||
            upload.FileId is null)
            throw new ArgumentException("A completed voice upload owned by this profile and channel is required.");
        var file = await database.FileObjects.AsNoTracking()
            .SingleOrDefaultAsync(x => x.FileId == upload.FileId, cancellationToken);
        if (file is null || file.State != FileObjectState.Ready || file.Size is <= 0 or > MaximumBytes)
            throw new ArgumentException("The voice upload exceeds its file limit or is unavailable.");
        // The blob read lease pins this immutable path through decoding without retaining
        // the reference-transition gate or a write transaction for the expensive work.
        return await blobs.OpenReadAsync(file.StorageKey, cancellationToken);
    }

    private static async Task<(long Length, byte[]? Data)> RunAsync(string executable, string[] arguments,
        int maximumBytes, bool retain, CancellationToken token)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        if (!process.Start()) throw new IOException("The voice decoder could not start.");
        await using var stop = token.Register(() =>
        {
            try
            {
                if (!process.HasExited) process.Kill(true);
            }
            catch (InvalidOperationException)
            {
            }
        });
        var errorTask = DrainAsync(process.StandardError.BaseStream, token);
        try
        {
            using var output = retain ? new MemoryStream() : null;
            var buffer = new byte[16_384];
            long length = 0;
            int count;
            while ((count = await process.StandardOutput.BaseStream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                length += count;
                if (length > maximumBytes) throw new ArgumentException("The decoded voice message exceeds its limit.");
                if (output is not null) await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            }

            await process.WaitForExitAsync(token).ConfigureAwait(false);
            await errorTask.ConfigureAwait(false);
            return process.ExitCode != 0
                ? throw new ArgumentException("The voice message cannot be decoded.")
                : (length, output?.ToArray());
        }
        finally
        {
            try
            {
                if (!process.HasExited) process.Kill(true);
            }
            catch (InvalidOperationException)
            {
            }

            // Killing a decoder is asynchronous; retain its handles until the owned child has exited.
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await errorTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private static async Task DrainAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[4096];
        while (await stream.ReadAsync(buffer, token).ConfigureAwait(false) > 0)
        {
        }
    }
}
