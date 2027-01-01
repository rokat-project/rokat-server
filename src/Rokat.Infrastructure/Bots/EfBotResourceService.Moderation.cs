using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Contracts;
using Rokat.Domain.Moderation;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Moderation;
using Rokat.Infrastructure.Security;
using Permission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Infrastructure.Bots;

public sealed partial class EfBotResourceService
{
    /// <summary>Applies ordinary member protection and durable sanctions without exposing human credentials or fingerprint evidence.</summary>
    public async Task<object> ModerateAsync(BotPrincipal actor, Guid userId, BotMemberModerationRequest request,
        IFingerprintProtection fingerprints, IRealtimeConnectionRegistry realtime, IMediaSessionStore media,
        CancellationToken ct)
    {
        if (request.Action is not ("timeout" or "untimeout" or "kick" or "ban" or "unban") ||
            string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 512 || userId == actor.UserId)
            throw Error("InvalidRequest");
        var result = await MutateAsync(actor, request.RequestId, "members.moderate", null, "members." + request.Action,
            new { userId, request }, async _ =>
            {
                await SessionMutationAccess.LockUsersAsync(database, [userId], ct);
                var user = await database.Users.SingleOrDefaultAsync(
                               x => x.Id == userId && !x.IsAnonymized && x.BotInstallationId == null &&
                                    x.IncomingWebhookId == null, ct)
                           ?? throw Error("BotTargetNotGranted");
                var protection = new AdministrationProtection(database);
                await protection.RequireAsync(actor.UserId, user.Id, ct: ct);
                var permission = request.Action switch
                {
                    "kick" => Permission.KickMembers,
                    "ban" or "unban" => Permission.BanMembers,
                    _ => Permission.ModerateMembers
                };
                await protection.RequireServerPermissionAsync(actor.UserId, permission, ct);
                var sessions = Array.Empty<Guid>();
                long version = 0;
                switch (request.Action)
                {
                    case "timeout":
                    case "untimeout":
                        var timeout = await database.MemberTimeouts.SingleOrDefaultAsync(x => x.UserId == userId, ct);
                        if (timeout is null) database.MemberTimeouts.Add(timeout = new MemberTimeout(userId));
                        if (request is { ExpectedVersion: null } or { Action: "timeout", Until: null })
                            throw Error("InvalidRequest");
                        timeout.Change(request.Action == "timeout" ? request.Until : null, request.Reason, "Bot",
                            clock.GetUtcNow(), request.ExpectedVersion);
                        version = timeout.Version;
                        await AutoModDeliveryQueue.EnqueueTimeoutAsync(database, userId, clock.GetUtcNow(), ct);
                        break;
                    case "ban":
                        var rule = new BanRule(Guid.NewGuid(), clock.GetUtcNow(), request.Until, request.Reason);
                        database.BanRules.Add(rule);
                        database.BanFingerprints.Add(new BanFingerprint(Guid.NewGuid(), rule.Id,
                            BanFingerprintKind.Profile,
                            fingerprints.ComputeIndex(userId.ToString("D")),
                            fingerprints.ProtectForDisplay(userId.ToString("D")), userId));
                        version = rule.Version;
                        goto case "kick";
                    case "kick":
                        var active = await database.AuthSessions.Where(x => x.UserId == userId && x.RevokedAt == null)
                            .OrderBy(x => x.Id).ToArrayAsync(ct);
                        await SessionMutationAccess.LockSessionsAsync(database, active.Select(x => (x.UserId, x.Id)),
                            ct);
                        foreach (var session in active) session.Revoke(clock.GetUtcNow());
                        sessions = [.. active.Select(x => x.Id)];
                        break;
                    case "unban":
                        var ids = await database.BanFingerprints.AsNoTracking()
                            .Where(x => x.UserId == userId && x.Kind == BanFingerprintKind.Profile)
                            .Select(x => x.BanRuleId).ToArrayAsync(ct);
                        var rules = await database.BanRules.Where(x => ids.Contains(x.Id) && x.RevokedAt == null)
                            .ToArrayAsync(ct);
                        // Do not revoke a broader IP/device sanction indirectly through its profile entry.
                        var ruleIds = rules.Select(ban => ban.Id).ToArray();
                        if (ruleIds.Length > 0 && await database.BanFingerprints.AnyAsync(
                                x => ruleIds.Contains(x.BanRuleId) && x.Kind != BanFingerprintKind.Profile, ct))
                            throw Error("BotTargetNotGranted");

                        foreach (var ban in rules)
                        {
                            ban.Revoke(clock.GetUtcNow());
                        }

                        break;
                }

                return new BotMemberSanctionResult(userId, request.Action, version, sessions);
            }, ct);
        if (result.SessionIds.Length == 0) return new { result.UserId, result.Action, result.Version };

        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            await Task.WhenAll(Task.WhenAll(result.SessionIds.Select(x => realtime.DisconnectSessionAsync(x,
                    request.Action == "ban" ? "Banned" : "Kicked", timeout.Token))),
                request.Action == "ban"
                    ? media.RevokeForBanAsync(result.SessionIds, timeout.Token)
                    : media.RevokeForKickAsync(result.SessionIds, timeout.Token));
        }

        return new { result.UserId, result.Action, result.Version };
    }

    private sealed record BotMemberSanctionResult(Guid UserId, string Action, long Version, Guid[] SessionIds);
}
