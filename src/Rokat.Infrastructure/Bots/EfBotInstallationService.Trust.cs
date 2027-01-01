using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Bots;

namespace Rokat.Infrastructure.Bots;

public sealed partial class EfBotInstallationService
{
    /// <summary>Reopens the exact preview origin outside the write transaction. Consent binds the returned bytes.</summary>
    private async Task<ServerIdentity?> VerifyPreviewAsync(BotInstallationIntent intent, CancellationToken ct)
    {
        if (new Uri(intent.ApplicationOrigin).Scheme == "https") return null;
        var application = Manifest(intent.ManifestJson, intent.ApplicationOrigin).ApplicationId;
        if (intent.ObservedIdentityKey is null) throw BotRemoteHttp.IdentityConflict();
        var peer = new ServerIdentity(application, intent.ObservedIdentityKey);
        await CheckBotTrustAsync(intent.ApplicationOrigin, application, peer, approve: false, ct);
        var fresh = await remote.FetchManifestAsync(intent.InstallationUrl, ct, peer);
        if (fresh.Identity != peer) throw BotRemoteHttp.IdentityConflict();
        if (BotManifestValidation.Hash(fresh.Json) != intent.ManifestHash) throw Conflict();
        return fresh.Identity;
    }

    /// <summary>A session or pending proposal alone cannot establish ownership of the installation endpoint.</summary>
    private async Task<ServerIdentity?> VerifyInstallationAsync(BotInstallation installation, CancellationToken ct)
    {
        var expected = await RequireBotTrustAsync(installation.ApplicationOrigin, installation.ApplicationId, ct);
        if (expected is null) return null;
        var fresh = await remote.FetchManifestAsync(installation.InstallationUrl, ct, expected);
        if (fresh.Identity != expected) throw BotRemoteHttp.IdentityConflict();
        return expected;
    }

    /// <summary>Preview is temporary. Only the consent transaction may commit a first-use binding.</summary>
    private async Task CheckBotTrustAsync(string origin, Guid applicationId, ServerIdentity? peer, bool approve,
        CancellationToken ct)
    {
        if (new Uri(origin).Scheme == "https") return;
        if (peer is null || peer.InstanceId != applicationId || !ServerIdentity.IsValidPublicKey(peer.PublicKey))
            throw BotRemoteHttp.IdentityConflict();
        var bindings = await database.BotServiceTrust.AsNoTracking()
            .Where(t => t.Origin == origin || t.ApplicationId == applicationId).ToListAsync(ct);
        if (bindings.Any(t => t.ApplicationId != applicationId || t.PublicKey != peer.PublicKey))
            throw BotRemoteHttp.IdentityConflict();
        if (approve && bindings.All(t => t.Origin != origin))
            database.BotServiceTrust.Add(new BotServiceTrust(origin, applicationId, peer.PublicKey));
    }

    private async Task<ServerIdentity?> RequireBotTrustAsync(string origin, Guid applicationId, CancellationToken ct)
    {
        if (new Uri(origin).Scheme == "https") return null;
        var saved = await database.BotServiceTrust.AsNoTracking().SingleOrDefaultAsync(t => t.Origin == origin, ct);
        if (saved is null || saved.ApplicationId != applicationId || !ServerIdentity.IsValidPublicKey(saved.PublicKey))
            throw BotRemoteHttp.IdentityConflict();
        return new ServerIdentity(applicationId, saved.PublicKey);
    }
}
