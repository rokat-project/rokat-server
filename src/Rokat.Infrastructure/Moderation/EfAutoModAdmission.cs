using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Moderation;
using Rokat.Domain.Channels;
using Rokat.Domain.Moderation;
using Rokat.Infrastructure.Persistence;
using ActionKind = Rokat.Domain.Moderation.AutoModActionKind;
using Permission = Rokat.Domain.Channels.ChannelPermission;
using Trigger = Rokat.Domain.Moderation.AutoModTrigger;

namespace Rokat.Infrastructure.Moderation;

/// <summary>Preserves the private durable publication decision and raises its public failure after commit.</summary>
public sealed record AutoModAdmissionResult(
    bool Blocked,
    string? Explanation = null,
    DateTimeOffset? TimeoutUntil = null,
    Guid? EventId = null,
    string? ErrorCode = null)
{
    public void ThrowIfBlocked()
    {
        if (Blocked) throw new AutoModException(ErrorCode ?? "AutoModBlocked", Explanation, TimeoutUntil);
    }
}

/// <summary>Protects interactive mutations using the durable timeout under the caller's profile write lock.</summary>
public static class MemberTimeoutAccess
{
    public static async Task RequireAsync(RokatDbContext database, Guid userId, TimeProvider clock,
        CancellationToken ct)
    {
        if (await database.Users.AsNoTracking()
                .AnyAsync(x => x.Id == userId && x.BotInstallationId != null, ct)) return;
        var now = clock.GetUtcNow();
        var timeout = await database.MemberTimeouts.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == userId, ct);
        if (timeout?.IsActive(now) == true)
            throw new AutoModException("MemberTimedOut", timeout.Reason, timeout.ExpiresAt, timeout.Version);
    }
}

/// <summary>Stages content decisions, rejection receipts and sanctions within the publication transaction.</summary>
public sealed class EfAutoModAdmission(
    RokatDbContext database,
    IChannelAuthorizationStore authorization,
    TimeProvider clock,
    AutoModBehaviorWindows? windows = null)
{
    public Task<AutoModAdmissionResult> CheckAsync(Guid userId, Guid scopeId, Guid requestId, string content,
        string fingerprint, bool editing, string eventType = "MessageSend", CancellationToken ct = default)
    {
        return CheckAsync(userId, scopeId, requestId, [content], fingerprint, editing, eventType, ct);
    }

    public async Task<AutoModAdmissionResult> CheckAsync(Guid userId, Guid scopeId, Guid requestId,
        IReadOnlyList<string> contents, string fingerprint, bool editing, string eventType = "MessageSend",
        CancellationToken ct = default)
    {
        if (database.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Moderation admission requires a publication transaction.");
        if (await database.Users.AsNoTracking().AnyAsync(x => x.Id == userId && x.BotInstallationId != null, ct))
            return new AutoModAdmissionResult(false);
        var operation = "Admission:" + eventType;
        fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scopeId + ":" + fingerprint)));
        var receipt = await database.AutoModReceipts.AsNoTracking().SingleOrDefaultAsync(x =>
            x.ActorId == userId && x.RequestId == requestId, ct);
        if (receipt is not null)
        {
            if (receipt.Operation != operation || receipt.PayloadHash != fingerprint)
                throw new AutoModException("Conflict");
            return JsonSerializer.Deserialize<AutoModAdmissionResult>(receipt.ResultJson)!;
        }

        await MemberTimeoutAccess.RequireAsync(database, userId, clock, ct);
        var permissions = await authorization.GetServerPermissionsAsync(userId, ct);
        if ((permissions & Permission.ManageServerSettings) != 0) return new AutoModAdmissionResult(false);
        await EfAutoModStore.LockPublicationSettingsAsync(database, ct);
        var rules = await database.AutoModRules.AsNoTracking()
            .Where(rule => rule.Enabled &&
                           database.AutoModSettings.Any(settings => settings.Id == 1 && settings.Enabled))
            .OrderBy(rule => rule.Id).ToListAsync(ct);
        if (rules.Count == 0) return new AutoModAdmissionResult(false);
        var roleIds = await database.UserRoles.AsNoTracking().Where(x => x.UserId == userId)
            .Select(x => x.RoleId).ToListAsync(ct);
        roleIds.Add(ChannelDefaults.EveryoneRoleId);
        if (roleIds.Contains(ChannelDefaults.CreatorRoleId)) return new AutoModAdmissionResult(false);
        var ancestors = await AutoModChannelExemptions.AncestorsAsync(database, scopeId, ct);
        var applicable = rules.Select(r => (Rule: r, Definition: r.Definition()))
            .Where(x => !x.Definition.ExemptRoleIds.Intersect(roleIds).Any() &&
                        !AutoModChannelExemptions.IsExempt(x.Definition.ExemptChannelIds, ancestors)).ToArray();
        var mentions = applicable.Any(x => x.Definition.Trigger != Trigger.CustomKeywords)
            ? await ResolveMentionsAsync(contents, ct)
            : ([], false);
        var matches = new List<AutoModMatchDto>();
        var actions = new List<AutoModAction>();
        var skippedActions = new List<AutoModActionResultDto>();
        var now = clock.GetUtcNow();
        var unavailable = false;
        var requestedBlock = false;
        string? contentFingerprint = null;
        var analysis = System.Diagnostics.Stopwatch.StartNew();
        foreach (var (rule, definition) in applicable)
            try
            {
                var facts = definition.Trigger == Trigger.SimpleSpam || definition.Mentions?.DetectSeries == true
                    ? (windows ?? AutoModBehaviorWindows.Shared).Observe(userId, requestId, scopeId,
                        contentFingerprint ??= FingerprintContents(contents), mentions.Targets, now, editing,
                        definition.Spam, definition.Mentions,
                        rule.Id)
                    : new AutoModAttemptFacts();
                var offset = 0;
                var ruleMatches = new List<AutoModMatch>();
                foreach (var text in contents)
                {
                    if (analysis.ElapsedMilliseconds > 100)
                        throw new TimeoutException("AutoMod analysis exceeded its budget.");
                    ruleMatches.AddRange(AutoModPolicy.Evaluate(definition, text, facts, mentions.Targets.Length,
                        mentions.All).Select(m => m.Start.HasValue ? m with { Start = m.Start + offset } : m));
                    if (analysis.ElapsedMilliseconds > 100)
                        throw new TimeoutException("AutoMod analysis exceeded its budget.");
                    offset += text.Length + 1;
                }

                if (ruleMatches.Count == 0) continue;
                requestedBlock |= definition.Actions.Any(a => a.Kind is ActionKind.BlockMessage or ActionKind.Timeout);
                matches.AddRange(ruleMatches.Select(m => new AutoModMatchDto(rule.Id, rule.Version, rule.Name,
                    m.Reason, m.Start, m.Length, (Contracts.Channels.AutoModTrigger)rule.Trigger)));
                var mayTimeout = definition.Actions.All(a => a.Kind != ActionKind.Timeout) ||
                                 await new Channels.AdministrationProtection(database)
                                     .CanActAsync(rule.ConfiguredBy, userId, ct: ct);
                actions.AddRange(definition.Actions.Where(a => a.Kind != ActionKind.Timeout || mayTimeout));
                if (!mayTimeout)
                    skippedActions.Add(new AutoModActionResultDto(Contracts.Channels.AutoModActionKind.Timeout, "Protected"));
            }
            catch (Exception e) when (e is TimeoutException or System.Text.RegularExpressions.RegexMatchTimeoutException
                                          or InvalidOperationException)
            {
                var blocking = definition.Actions.Any(a => a.Kind is ActionKind.BlockMessage or ActionKind.Timeout);
                unavailable |= blocking;
                matches.Add(new AutoModMatchDto(rule.Id, rule.Version, rule.Name, "AnalysisUnavailable",
                    Trigger: (Contracts.Channels.AutoModTrigger)rule.Trigger));
            }

        if (matches.Count == 0) return new AutoModAdmissionResult(false);
        var blocked = unavailable || requestedBlock;
        DateTimeOffset? timeoutUntil = null;
        if (!unavailable)
        {
            var seconds = actions.Where(a => a.Kind == ActionKind.Timeout).Select(a => a.TimeoutSeconds ?? 0)
                .DefaultIfEmpty().Max();
            if (seconds > 0)
            {
                var timeout = await database.MemberTimeouts.SingleOrDefaultAsync(x => x.UserId == userId, ct);
                if (timeout is null) database.MemberTimeouts.Add(timeout = new MemberTimeout(userId));
                timeout.Change(now.AddSeconds(seconds), "AutoMod", "AutoMod", now, extendOnly: true);
                timeoutUntil = timeout.ExpiresAt;
                await AutoModDeliveryQueue.EnqueueTimeoutAsync(database, userId, now, ct);
            }
        }

        var explanation = actions.Select(a => a.PublicExplanation).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        var results = actions.DistinctBy(a => (a.Kind, a.AlertChannelId)).Select(a => new AutoModActionResultDto(
            (Contracts.Channels.AutoModActionKind)a.Kind,
            unavailable && a.Kind == ActionKind.Timeout ? "NotApplied" :
            a.Kind == ActionKind.Alert ? "Pending" : "Applied",
            a.AlertChannelId)).Concat(skippedActions).Distinct().ToArray();
        var entry = new AutoModEvent(Guid.NewGuid(), userId, scopeId, requestId, eventType,
            string.Join("\n", contents), JsonSerializer.Serialize(matches), JsonSerializer.Serialize(results), blocked,
            now);
        database.AutoModEvents.Add(entry);
        database.AutoModDeliveries.Add(new AutoModDelivery(Guid.NewGuid(), userId, "Event", now, entry.Id));
        var decision = new AutoModAdmissionResult(blocked, explanation, timeoutUntil, entry.Id,
            unavailable ? "AutoModUnavailable" : null);
        if (blocked)
            database.AutoModReceipts.Add(new AutoModReceipt(userId, requestId, operation, fingerprint,
                JsonSerializer.Serialize(decision), now));
        return decision;
    }

    private static string FingerprintContents(IReadOnlyList<string> contents)
    {
        var normalized = AutoModPolicy.Fingerprint(string.Join("\n", contents));
        return normalized.Length == 0
            ? ""
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    public async Task<(string[] Targets, bool All)> ResolveMentionsAsync(IReadOnlyList<string> contents,
        CancellationToken ct)
    {
        if (!contents.Any(s => s.Contains('@'))) return ([], false);
        var profiles = await database.Users.AsNoTracking().Where(x => !x.IsAnonymized)
            .Select(x => new { x.Id, x.DisplayName }).ToArrayAsync(ct);
        var roles = await database.Roles.AsNoTracking().Select(x => new { x.Id, x.Name }).ToArrayAsync(ct);
        var names = profiles.Select(x => x.DisplayName).Concat(roles.Select(x => x.Name)).Append("all").ToArray();
        var found = contents.SelectMany(c => MessageMentionPolicy.FindMentions(c, names)).Select(match => match.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ([.. profiles.Where(p => found.Contains(p.DisplayName)).Select(p => "u:" + p.Id)
                .Concat(roles.Where(r => found.Contains(r.Name)).Select(r => "r:" + r.Id)).Distinct()],
            found.Contains("all"));
    }
}
