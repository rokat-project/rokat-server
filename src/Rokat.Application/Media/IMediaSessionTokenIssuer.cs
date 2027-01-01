namespace Rokat.Application.Media;

/// <summary>Issues room- and source-scoped tokens without exposing the server's SFU secret.</summary>
public interface IMediaSessionTokenIssuer
{
    MediaAccessToken Create(MediaSessionAccess access);
}
