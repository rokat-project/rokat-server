using System.IdentityModel.Tokens.Jwt;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using Rokat.Application.Media;

namespace Rokat.Infrastructure.Media;

/// <summary>Creates short-lived room-scoped media grants signed with the server media secret.</summary>
public sealed class MediaTokenService(MediaOptions options, TimeProvider timeProvider) : IMediaSessionTokenIssuer
{
    internal const string TokenIssuer = "rokat-media";

    public MediaAccessToken Create(MediaSessionAccess access)
    {
        options.Validate();
        if (!options.Enabled) throw new MediaAccessException("MediaDisabled");
        var sources = MediaSourceNames.ToNames(access.Sources);
        var now = timeProvider.GetUtcNow();
        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(now.Add(options.TokenTtl).ToUnixTimeSeconds());
        var header = new JwtHeader(new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.ApiSecret)), SecurityAlgorithms.HmacSha256));
        var payload = new JwtPayload
        {
            ["iss"] = TokenIssuer,
            ["sub"] = access.Identity,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = expiresAt.ToUnixTimeSeconds(),
            ["video"] = new Dictionary<string, object>
            {
                ["roomJoin"] = true,
                ["room"] = access.RoomName,
                ["canPublish"] = sources.Count > 0,
                ["canPublishData"] = false,
                ["canSubscribe"] = access.CanSubscribe,
                ["canPublishSources"] = sources,
                ["canUpdateOwnMetadata"] = false
            }
        };
        var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(header, payload));
        return new MediaAccessToken(new Uri(options.PublicUrl), token, expiresAt);
    }
}
