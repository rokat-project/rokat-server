using Rokat.Application.Concurrency;

namespace Rokat.Application.Security;

/// <summary>Bounds buffered profile updates and native image processing across the server process.</summary>
public static class ProfileImageProcessingGate
{
    // Each update can contain an avatar and a banner. Acquire before reading the multipart body so
    // requests waiting for a decoder do not accumulate their own copies of both image payloads.
    private static readonly SemaphoreSlim Updates = new(2, 2);

    // One permitted source bitmap can occupy 64 MB before encoding, regardless of upload size.
    private static readonly SemaphoreSlim Images = new(2, 2);

    // Long GIF emoji must not occupy both image slots. Wait here before acquiring an image slot.
    private static readonly SemaphoreSlim HeavyEmojiImages = new(1, 1);

    public static ValueTask<IDisposable> EnterUpdateAsync(CancellationToken cancellationToken = default)
    {
        return SemaphoreLease.EnterAsync(Updates, cancellationToken);
    }

    public static ValueTask<IDisposable> EnterImageAsync(CancellationToken cancellationToken = default)
    {
        return SemaphoreLease.EnterAsync(Images, cancellationToken);
    }

    /// <summary>Admits one expensive emoji animation before it competes for a shared image slot.</summary>
    public static ValueTask<IDisposable> EnterHeavyEmojiAsync(CancellationToken cancellationToken = default)
    {
        return SemaphoreLease.EnterAsync(HeavyEmojiImages, cancellationToken);
    }
}
