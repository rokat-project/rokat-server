using System.IdentityModel.Tokens.Jwt;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Rokat.Application.Media;

namespace Rokat.Infrastructure.Media;

/// <summary>Validates SFU JWTs against live admissions and replaces cached grants with current server permissions.</summary>
public sealed class MediaSignalingAuthorization(
    MediaOptions options,
    IMediaSignalingAdmissionStore admissions,
    TimeProvider clock)
{
    public async Task<MediaSignalingPermit> AuthorizeAsync(string token, CancellationToken ct = default)
    {
        if (!options.Enabled || token.Length is 0 or > 16384)
            throw new UnauthorizedAccessException();
        JwtSecurityToken jwt;
        try
        {
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false, MaximumTokenSizeInBytes = 16384 };
            handler.ValidateToken(token, new TokenValidationParameters
            {
                ValidIssuer = MediaTokenService.TokenIssuer,
                ValidateAudience = false,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.ApiSecret)),
                ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                RequireExpirationTime = true,
                ValidateLifetime = true,
                LifetimeValidator = (notBefore, expires, _, _) =>
                    expires is not null && expires > clock.GetUtcNow().UtcDateTime &&
                    (notBefore is null || notBefore <= clock.GetUtcNow().UtcDateTime.AddSeconds(2))
            }, out var verified);
            jwt = (JwtSecurityToken)verified;
        }
        catch (Exception exception) when (exception is SecurityTokenException or ArgumentException)
        {
            throw new UnauthorizedAccessException("Invalid media token.");
        }

        string room;
        try
        {
            using var video = JsonDocument.Parse(jwt.Claims.Single(x => x.Type == "video").Value);
            if (!video.RootElement.GetProperty("roomJoin").GetBoolean()) throw new UnauthorizedAccessException();
            room = video.RootElement.GetProperty("room").GetString() ?? throw new UnauthorizedAccessException();
            if (jwt.Subject.Length is 0 or > 256 || room.Length is 0 or > 256) throw new UnauthorizedAccessException();
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException
                                              or KeyNotFoundException)
        {
            throw new UnauthorizedAccessException("Invalid media grant.");
        }

        var permit = await admissions.AuthorizeSignalingAsync(jwt.Subject, room, ct);
        return new MediaSignalingPermit(permit.Access.UserId,
            permit.Access.AuthSessionId, permit.Revoked, permit.Access.Identity, permit.Access.RoomName,
            permit.Access.BotInstallationId.HasValue, permit.Access);
    }
}
