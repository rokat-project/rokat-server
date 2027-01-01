using System.Text;

namespace Rokat.Application.Media;

/// <summary>Validates client media grants and the server credentials used to sign them.</summary>
public sealed class MediaOptions
{
    public bool Enabled { get; set; }

    /// <summary>Optional signaling origin override; server configuration derives it from PublicServerUrl when empty.</summary>
    public string PublicUrl { get; set; } = string.Empty;

    public string ApiSecret { get; set; } = string.Empty;
    public TimeSpan TokenTtl { get; set; } = TimeSpan.FromMinutes(1);

    internal void RequireEnabled()
    {
        if (!Enabled) throw new MediaAccessException("MediaDisabled");
    }

    public void Validate()
    {
        if (!Enabled) return;

        if (string.IsNullOrWhiteSpace(ApiSecret) || Encoding.UTF8.GetByteCount(ApiSecret) < 32)
            throw new InvalidOperationException(
                "Rokat:Media:ApiSecret must contain at least 32 UTF-8 bytes when media is enabled.");

        if (!ApplicationAddressPolicy.TryParseSignalingOrigin(PublicUrl, requireTls: false, out _))
            throw new InvalidOperationException(
                "Rokat:Media:PublicUrl must be a ws or wss origin without credentials or query parameters.");

        if (TokenTtl < TimeSpan.FromSeconds(30) || TokenTtl > TimeSpan.FromMinutes(5))
            throw new InvalidOperationException("Rokat:Media:TokenTtl must be between 30 seconds and 5 minutes.");
    }
}

public sealed record MediaAccessToken(Uri ServerUrl, string Token, DateTimeOffset ExpiresAt);
