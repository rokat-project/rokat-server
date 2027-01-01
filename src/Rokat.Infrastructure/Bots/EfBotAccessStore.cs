using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Security;
using Rokat.Domain.Bots;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Bots;

/// <summary>Authenticates opaque machine sessions and observes consent and revocation afresh on every access.</summary>
public sealed class EfBotAccessStore(RokatDbContext database, ITokenDigest digest, TimeProvider clock) : IBotAccessStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<BotPrincipal> AuthenticateAsync(string bearer, CancellationToken cancellationToken = default)
    {
        if (bearer is null || bearer.Length > 512 || !bearer.StartsWith("bot_", StringComparison.Ordinal) ||
            bearer.Length < 38 || !Guid.TryParseExact(bearer.AsSpan(4, 32), "N", out var id) || bearer[36] != '_')
            throw InvalidCredentials();
        var session = await database.BotSessions.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (session is null || !(digest.Verify(bearer, session.AccessTokenHash) ||
                                 (session.PreviousAccessTokenHash is { } previous &&
                                  session.PreviousAccessExpiresAt > clock.GetUtcNow() &&
                                  digest.Verify(bearer, previous)))) throw InvalidCredentials();
        var installation = await database.BotInstallations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == session.InstallationId, cancellationToken);
        if (installation is null) throw InvalidCredentials();
        var principal = new BotPrincipal(installation.BotProfileId, installation.Id, session.Id,
            session.AuthorizationGeneration);
        await RequireCurrentAsync(principal, cancellationToken);
        return principal;
    }

    public async Task<BotAccessContext> RequireCurrentAsync(BotPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        if (database.Database.CurrentTransaction is not null)
        {
            await SessionMutationAccess.LockUsersAsync(database, [principal.UserId], cancellationToken);
            await database.BotInstallations.Where(x => x.Id == principal.InstallationId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Version, x => x.Version), cancellationToken);
            await database.BotSessions.Where(x => x.Id == principal.SessionId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.AuthorizationGeneration, x => x.AuthorizationGeneration),
                    cancellationToken);
        }

        var installation = await database.BotInstallations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == principal.InstallationId, cancellationToken);
        if (installation is null || installation.BotProfileId != principal.UserId) throw InvalidCredentials();
        installation.RequireActive();
        var session = await database.BotSessions.AsNoTracking().SingleOrDefaultAsync(
            x => x.Id == principal.SessionId && x.InstallationId == principal.InstallationId, cancellationToken);
        if (session is null || session.RevokedAt is not null || session.ExpiresAt <= clock.GetUtcNow() ||
            session.AuthorizationGeneration != installation.AuthorizationGeneration ||
            principal.AuthorizationGeneration != installation.AuthorizationGeneration) throw InvalidCredentials();
        var manifest = JsonSerializer.Deserialize<BotManifestDto>(installation.ManifestJson, Json);
        if (!BotApiVersions.Supported.Contains(session.ApiVersion) ||
            manifest?.SupportedApiVersions?.Contains(session.ApiVersion) != true)
            throw new BotRuleException("BotApiVersionUnsupported", "This session uses an unsupported bot API version.");
        return Context(installation);
    }

    public async Task<BotAccessContext> RequireRuntimeAsync(BotPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        var current = await RequireCurrentAsync(principal, cancellationToken);
        var lease = await database.BotSessions.AsNoTracking().Where(x => x.Id == principal.SessionId)
            .Select(x => x.ApplicationLeaseExpiresAt).SingleOrDefaultAsync(cancellationToken);
        if (lease is null || lease <= clock.GetUtcNow())
            throw new Rokat.Application.Channels.TextChannelException("BotLeaseExpired",
                "The runtime application lease has expired.");
        return current;
    }

    public async Task RecordActivityAsync(BotPrincipal principal, CancellationToken cancellationToken = default)
    {
        await RequireCurrentAsync(principal, cancellationToken);
        var now = clock.GetUtcNow();
        await database.BotSessions.Where(x => x.Id == principal.SessionId && x.RevokedAt == null &&
                                              x.AuthorizationGeneration == principal.AuthorizationGeneration &&
                                              x.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastActivityAt, now)
                .SetProperty(x => x.ApplicationLeaseExpiresAt, now.AddSeconds(45)), cancellationToken);
        await database.BotInstallations.Where(x =>
                x.Id == principal.InstallationId && x.State == BotInstallationState.Active &&
                x.AuthorizationGeneration == principal.AuthorizationGeneration)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastActivityAt, now), cancellationToken);
        database.NotifyProfileActivityChanged(principal.UserId);
    }

    private static BotAccessContext Context(BotInstallation installation)
    {
        var channels = (JsonSerializer.Deserialize<Guid[]>(installation.ChannelsJson) ?? []).ToHashSet();
        return new BotAccessContext(installation.Id,
            JsonSerializer.Deserialize<string[]>(installation.PermissionsJson) ?? [], (Guid[])[.. channels]);
    }

    private static ConnectionSecurityException InvalidCredentials()
    {
        return new ConnectionSecurityException("The bot credentials are invalid or expired.", "BotCredentialsInvalid");
    }
}
