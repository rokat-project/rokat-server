using SkiaSharp;

namespace Rokat.Server.Catalog;

/// <summary>Produces a bounded, static JPEG for the catalog from the published server icon.</summary>
internal static class CatalogIconEncoder
{
    internal static byte[] Encode(byte[] source)
    {
        using var data = SKData.CreateCopy(source);
        using var codec = SKCodec.Create(data) ?? throw new ArgumentException("Invalid server icon.");
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > 16_000_000 ||
            (codec.FrameCount > 1 && codec.EncodedFormat != SKEncodedImageFormat.Webp))
            throw new ArgumentException("Invalid server icon dimensions.");
        var decoded = new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var original = new SKBitmap(decoded);
        if (codec.GetPixels(decoded, original.GetPixels(), original.RowBytes, new SKCodecOptions(0)) != SKCodecResult.Success)
            throw new ArgumentException("Invalid server icon pixels.");
        using var output = new SKBitmap(256, 256);
        using var canvas = new SKCanvas(output);
        canvas.Clear(SKColors.Black);
        using var image = SKImage.FromBitmap(original);
        var size = Math.Min(info.Width, info.Height);
        var sourceRect = SKRect.Create((info.Width - size) / 2f, (info.Height - size) / 2f, size, size);
        canvas.DrawImage(image, sourceRect, SKRect.Create(output.Width, output.Height),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
        using var result = SKImage.FromBitmap(output);
        using var encoded = result.Encode(SKEncodedImageFormat.Jpeg, 85) ??
                            throw new ArgumentException("Cannot encode server icon.");
        return encoded.ToArray();
    }
}
