namespace Rokat.Domain.Media;

public enum MediaSessionState
{
    Pending,
    Connected,
    Revoked
}

[Flags]
public enum MediaPublishSources
{
    None = 0,
    Microphone = 1,
    Camera = 2,
    Screen = 4,
    ScreenAudio = 8
}
