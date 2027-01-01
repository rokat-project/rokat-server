using Rokat.Application.Operations;
using Rokat.Application.Security;
using Rokat.Infrastructure.Security;
using SkiaSharp;

namespace Rokat.Infrastructure.Operations;

/// <summary>Renders the public square icon without exposing the administrator's source image.</summary>
internal static class ServerBannerProcessor
{
    public static async Task<ServerCoverMedia> PrepareAsync(byte[] bytes, ProfileCropDto crop,
        CancellationToken cancellationToken)
    {
        using var processing = await ProfileImageProcessingGate.EnterImageAsync(cancellationToken);
        return await Task.Run(() =>
        {
            if (!ServerBannerCropPolicy.IsValid(crop)) throw new ArgumentException("Invalid server image crop.");
            if (bytes.Length is 0 or > ServerAppearanceLimits.BannerUploadBytes)
                throw new ArgumentException("Server banner exceeds 8 MiB.");
            using var data = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(data) ?? throw new ArgumentException("Invalid server banner.");
            var info = codec.Info;
            if (codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg
                    or SKEncodedImageFormat.Webp or SKEncodedImageFormat.Gif)
                || info.Width <= 0 || info.Height <= 0 ||
                (long)info.Width * info.Height > 16_000_000)
                throw new ArgumentException("Use PNG, JPEG, GIF or WebP up to 16 megapixels.");
            cancellationToken.ThrowIfCancellationRequested();
            var region = ServerBannerCropPolicy.SourceRegion(info.Width, info.Height, crop);
            var source = SKRect.Create((float)region.X, (float)region.Y, (float)region.Size, (float)region.Size);
            var decodedInfo = new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var original = new SKBitmap(decodedInfo);
            if (codec.FrameCount > 1)
            {
                if (codec.EncodedFormat is not (SKEncodedImageFormat.Gif or SKEncodedImageFormat.Webp))
                    throw new ArgumentException("Use GIF or WebP for animated server icons.");
                return new ServerCoverMedia(EncodeAnimation(codec, original, source, cancellationToken), "image/webp");
            }

            if (codec.GetPixels(decodedInfo, original.GetPixels()) != SKCodecResult.Success)
                throw new ArgumentException("Invalid server banner pixels.");
            using var output = new SKBitmap(ServerAppearanceLimits.BannerWidth, ServerAppearanceLimits.BannerHeight);
            using var canvas = new SKCanvas(output);
            DrawCrop(canvas, original, source, output.Width);
            using var image = SKImage.FromBitmap(output);
            using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 85) ??
                                throw new ArgumentException("Cannot encode server banner.");
            if (encoded.Size > ServerAppearanceLimits.BannerStoredBytes)
                throw new ArgumentException("Server banner is too large.");
            cancellationToken.ThrowIfCancellationRequested();
            return new ServerCoverMedia(encoded.ToArray(), "image/jpeg");
        }, cancellationToken);
    }

    private static void DrawCrop(SKCanvas canvas, SKBitmap pixels, SKRect source, int size)
    {
        canvas.Clear(SKColors.Black);
        using var image = SKImage.FromBitmap(pixels);
        canvas.DrawImage(image, source, SKRect.Create(size, size),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
    }

    private static byte[] EncodeAnimation(SKCodec codec, SKBitmap original, SKRect source, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var size = Math.Clamp((int)Math.Round(source.Width), 1, ServerAppearanceLimits.BannerWidth);
        try
        {
            // Reduce resolution instead of dropping frames when the public icon exceeds its byte budget.
            for (; size > 0; size /= 2)
            {
                using var output = new SKBitmap(size, size, SKColorType.Bgra8888, SKAlphaType.Opaque);
                using var canvas = new SKCanvas(output);
                using var animation = new ServerIconWebpWriter(size);
                var complete = AvatarFileStorage.DecodeFrames(codec, original, codec.FrameCount, deadline.Token,
                    consume: (pixels, duration) =>
                    {
                        pixels.NotifyPixelsChanged();
                        DrawCrop(canvas, pixels, source, size);
                        return animation.TryAppend(output, duration);
                    });
                deadline.Token.ThrowIfCancellationRequested();
                if (complete) return animation.Finish();
            }
        }
        catch (ProfileException exception)
        {
            throw new ArgumentException("Invalid server icon frame.", exception);
        }
        catch (OperationCanceledException exception) when (!token.IsCancellationRequested)
        {
            throw new ArgumentException("Server icon processing timed out.", exception);
        }
        throw new ArgumentException("The animated server icon exceeds the public image size limit.");
    }
}
