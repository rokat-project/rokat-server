using Rokat.Domain.Media;

namespace Rokat.Application.Media;

/// <summary>Maps publication flags to protocol source names and rejects unknown source names.</summary>
public static class MediaSourceNames
{
    private static readonly (MediaPublishSources Source, string Name)[] Sources =
    [
        (MediaPublishSources.Microphone, "microphone"),
        (MediaPublishSources.Camera, "camera"),
        (MediaPublishSources.Screen, "screen_share"),
        (MediaPublishSources.ScreenAudio, "screen_share_audio")
    ];

    public static List<string> ToNames(MediaPublishSources sources)
    {
        return [.. Sources
            .Where(source => sources.HasFlag(source.Source)).Select(source => source.Name)];
    }

    public static MediaPublishSources FromNames(IReadOnlyList<string>? names)
    {
        var sources = MediaPublishSources.None;
        foreach (var name in names ?? [])
        {
            var source = Sources.FirstOrDefault(source => source.Name == name).Source;
            if (source == MediaPublishSources.None) throw new ArgumentException("Invalid publication source.");
            sources |= source;
        }

        return sources;
    }
}
