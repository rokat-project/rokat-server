using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Moderation;
using Rokat.Application.Security;
using Rokat.Contracts;
using Rokat.Domain.Moderation;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;
using Permission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Infrastructure.Moderation;

/// <summary>Persists versioned rules and sanctions and projects private journal content through current authorization.</summary>
public sealed class EfAutoModStore(
    RokatDbContext database,
    IChannelAuthorizationStore authorization,
    TimeProvider clock,
    IRealtimeConnectionRegistry? realtime = null) : IAutoModStore
{
    public async Task<AutoModSettingsDto> ReadSettingsAsync(CancellationToken ct = default)
    {
        var settings = await database.AutoModSettings.AsNoTracking().SingleAsync(x => x.Id == 1, ct);
        return Map(settings);
    }

    public async Task<AutoModSettingsDto> UpdateSettingsAsync(SessionPrincipal actor,
        UpdateAutoModSettingsRequest request, CancellationToken ct = default)
    {
        await using var tx = await database.BeginChannelMutationAsync(ct);
        await SessionMutationAccess.RequireAsync(database, actor, clock, ct);
        await RequireAsync(actor.UserId, Permission.ManageAutoMod, ct);
        await LockSettingsAsync(ct);
        var hash = Hash(request);
        if (await ReceiptAsync(actor.UserId, request.RequestId, "SettingsUpdate", hash, ct) is { } replay)
            return JsonSerializer.Deserialize<AutoModSettingsDto>(replay)!;

        var settings = await database.AutoModSettings.SingleAsync(x => x.Id == 1, ct);
        if (settings.Version != request.ExpectedVersion)
            throw new AutoModException("Conflict", currentVersion: settings.Version);
        settings.SetEnabled(request.Enabled, request.ExpectedVersion);
        var result = Map(settings);
        AddReceipt(actor.UserId, request.RequestId, "SettingsUpdate", hash, result);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<AutoModCatalogDto> GetCatalogAsync(Guid actorId, CancellationToken ct = default)
    {
        var permissions = await authorization.GetServerPermissionsAsync(actorId, ct);
        if ((permissions & Permission.ManageAutoMod) == 0)
            throw new AutoModException("Forbidden");
        var channels = await database.Channels.AsNoTracking().OrderBy(x => x.Position).ToArrayAsync(ct);
        var access =
            await authorization.GetEffectiveBatchAsync([actorId], (Guid[])[.. channels.Select(channel => channel.Id)], ct);
        var choices = channels.Where(channel => access.GetEffective(actorId, channel.Id).Has(Permission.ViewChannel))
            .Select(channel => new AutoModChannelChoiceDto(channel.Id, channel.Name,
                (Rokat.Contracts.Channels.ChannelType)channel.Type)).ToList();
        var roles = await database.Roles.AsNoTracking().OrderBy(x => x.Name)
            .Select(x => new AutoModRoleChoiceDto(x.Id, x.Name)).ToArrayAsync(ct);
        return new AutoModCatalogDto(Roles: roles, Channels: choices, Settings: await ReadSettingsAsync(ct));
    }

    public async Task<AutoModRulesResponse> GetRulesAsync(Guid actorId, CancellationToken ct = default)
    {
        await RequireAsync(actorId, Permission.ManageAutoMod, ct);
        return new AutoModRulesResponse((AutoModRuleDto[])[.. (await database.AutoModRules.AsNoTracking().OrderBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .ToArrayAsync(ct)).Select(Map)]);
    }

    public async Task<AutoModRuleDto> WriteRuleAsync(SessionPrincipal actor, Guid? id,
        AutoModRuleWriteRequest request, CancellationToken ct = default)
    {
        await RequireAsync(actor.UserId, Permission.ManageAutoMod, ct);
        var definition = AutoModPolicy.Validate(Definition(request));
        var operation = id.HasValue ? "RuleUpdate" : "RuleCreate";
        var hash = Hash(new { id, request });
        await using var tx = await database.BeginChannelMutationAsync(ct);
        await SessionMutationAccess.RequireAsync(database, actor, clock, ct);
        await RequireAsync(actor.UserId, Permission.ManageAutoMod, ct);
        if (request.Actions.Any(a => a.Kind == Contracts.Channels.AutoModActionKind.Timeout))
            await RequireAsync(actor.UserId, Permission.ModerateMembers, ct);
        await LockSettingsAsync(ct);
        var replay = await ReceiptAsync(actor.UserId, request.RequestId, operation, hash, ct);
        if (replay is not null) return JsonSerializer.Deserialize<AutoModRuleDto>(replay)!;
        var roleIds = request.ExemptRoleIds.Distinct().ToArray();
        if (roleIds.Length > 0 && await database.Roles.CountAsync(x => roleIds.Contains(x.Id), ct) != roleIds.Length)
            throw new AutoModException("AutoModInvalid");
        var channelIds = request.ExemptChannelIds.Concat(request.Actions
                .Where(action => action.AlertChannelId.HasValue).Select(action => action.AlertChannelId!.Value))
            .Distinct()
            .ToArray();
        if (channelIds.Length > 0)
        {
            var access = await authorization.GetEffectiveBatchAsync([actor.UserId], channelIds, ct);
            if (channelIds.Any(channelId => !access.GetEffective(actor.UserId, channelId).Has(Permission.ViewChannel)))
                throw new AutoModException("Forbidden");
        }

        var alertIds = request.Actions.Where(action => action.Kind == Contracts.Channels.AutoModActionKind.Alert)
            .Select(action => action.AlertChannelId).Distinct().ToArray();
        if (alertIds.Length > 0 && await database.Channels.CountAsync(x => alertIds.Contains(x.Id) &&
                                                                           x.Type == ChannelType.Text &&
                                                                           x.ArchivedAt == null, ct) != alertIds.Length)
            throw new AutoModException("AutoModInvalid");
        AutoModRule rule;
        if (id is { } ruleId)
        {
            rule = await database.AutoModRules.SingleOrDefaultAsync(x => x.Id == ruleId, ct)
                   ?? throw new AutoModException("AutoModRuleNotFound");
            if (request.ExpectedVersion != rule.Version)
                throw new AutoModException("Conflict", currentVersion: rule.Version);
            rule.Replace(definition, request.Enabled, rule.Version, clock.GetUtcNow(), actor.UserId);
        }
        else
        {
            if (request.ExpectedVersion is not null and not 0 || request.Enabled)
                throw new AutoModException("AutoModInvalid");
            var quota = request.Trigger == Contracts.Channels.AutoModTrigger.CustomKeywords ? 6 : 1;
            if (await database.AutoModRules.CountAsync(x => x.Trigger == definition.Trigger, ct) >= quota)
                throw new AutoModException("AutoModInvalid", "The rule quota has been reached.");
            rule = new AutoModRule(Guid.NewGuid(), actor.UserId, definition, clock.GetUtcNow());
            database.AutoModRules.Add(rule);
        }

        var result = Map(rule);
        AddReceipt(actor.UserId, request.RequestId, operation, hash, result);
        database.AutoModDeliveries.Add(new AutoModDelivery(Guid.NewGuid(), actor.UserId, "Rules", clock.GetUtcNow()));
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task DeleteRuleAsync(SessionPrincipal actor, Guid id, AutoModRuleDeleteRequest request,
        CancellationToken ct = default)
    {
        await using var tx = await database.BeginChannelMutationAsync(ct);
        await SessionMutationAccess.RequireAsync(database, actor, clock, ct);
        await RequireAsync(actor.UserId, Permission.ManageAutoMod, ct);
        await LockSettingsAsync(ct);
        var hash = Hash(new { id, request });
        if (await ReceiptAsync(actor.UserId, request.RequestId, "RuleDelete", hash, ct) is not null) return;
        var rule = await database.AutoModRules.SingleOrDefaultAsync(x => x.Id == id, ct)
                   ?? throw new AutoModException("AutoModRuleNotFound");
        if (rule.Version != request.ExpectedVersion)
            throw new AutoModException("Conflict", currentVersion: rule.Version);
        database.AutoModRules.Remove(rule);
        AddReceipt(actor.UserId, request.RequestId, "RuleDelete", hash, true);
        database.AutoModDeliveries.Add(new AutoModDelivery(Guid.NewGuid(), actor.UserId, "Rules", clock.GetUtcNow()));
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<AutoModTestResultDto> TestAsync(Guid actorId, AutoModTestRequest request,
        CancellationToken ct = default)
    {
        await RequireAsync(actorId, Permission.ManageAutoMod, ct);
        if (request.Content is null || request.Content.Length > Domain.Channels.Message.MaximumContentLength)
            throw new AutoModException("AutoModInvalid");
        if (!(await authorization.GetEffectiveAsync(actorId, request.ChannelId, ct)).Has(Permission.ViewChannel))
            throw new AutoModException("Forbidden");
        var definitions = new List<(Guid Id, long Version, AutoModDefinition Definition)>();
        if (request.Draft is { } draft)
            definitions.Add((request.RuleId ?? Guid.Empty, 0, AutoModPolicy.Validate(Definition(draft))));
        else
        {
            var rules = await database.AutoModRules.AsNoTracking()
                .Where(x => !request.RuleId.HasValue || x.Id == request.RuleId).ToArrayAsync(ct);
            definitions.AddRange(rules.Select(rule => (rule.Id, rule.Version, rule.Definition())));
        }
        var ancestors = await AutoModChannelExemptions.AncestorsAsync(database, request.ChannelId, ct);
        var mentions =
            await new EfAutoModAdmission(database, authorization, clock).ResolveMentionsAsync([request.Content], ct);
        var context = request.Context ?? new AutoModTestContextDto();
        if (context.RepeatedTextAttempts < 0 || context.PublicationAttempts < 0 || context.DistinctScopes < 0 ||
            context.SeriesUniqueMentions < 0)
            throw new AutoModException("AutoModInvalid");
        var facts = new AutoModAttemptFacts(context.RepeatedTextAttempts, context.PublicationAttempts,
            context.DistinctScopes, context.SeriesUniqueMentions);
        var matches = new List<AutoModMatchDto>();
        var actions = new List<AutoModActionDto>();
        foreach (var (id, version, definition) in definitions)
        {
            if (AutoModChannelExemptions.IsExempt(definition.ExemptChannelIds, ancestors)) continue;
            var found = AutoModPolicy.Evaluate(definition, request.Content, facts, mentions.Targets.Length,
                mentions.All);
            if (found.Count == 0) continue;
            matches.AddRange(found.Select(m => new AutoModMatchDto(id, version, definition.Name, m.Reason, m.Start,
                m.Length,
                (Contracts.Channels.AutoModTrigger)definition.Trigger)));
            actions.AddRange(ConvertActions(definition.Actions));
        }

        return new AutoModTestResultDto(
            actions.Any(a =>
                a.Kind is Contracts.Channels.AutoModActionKind.BlockMessage
                    or Contracts.Channels.AutoModActionKind.Timeout),
            matches, (AutoModActionDto[])[.. actions.Distinct()]);
    }

    public async Task<AutoModEventPageDto> GetEventsAsync(Guid actorId, AutoModEventQuery query,
        CancellationToken ct = default)
    {
        await RequireAsync(actorId, Permission.ManageAutoMod, ct);
        var settings = await database.ServerSettings.AsNoTracking().SingleOrDefaultAsync(ct);
        var cutoff = DataRetentionPolicy.Cutoff(clock.GetUtcNow(), settings?.LogRetentionDays ?? 30);
        var binding = Hash(query with { Cursor = null });
        var before = clock.GetUtcNow().AddMilliseconds(1);
        Guid? beforeId = null;
        if (query.Cursor is { } cursor)
            try
            {
                var c = JsonSerializer.Deserialize<Cursor>(Convert.FromBase64String(cursor))!;
                if (c.Binding != binding) throw new AutoModException("AutoModInvalid");
                before = c.Before;
                beforeId = c.Id;
            }
            catch (Exception e) when (e is FormatException or JsonException)
            {
                throw new AutoModException("AutoModInvalid");
            }

        var rows = database.AutoModEvents.AsNoTracking().Where(x => x.CreatedAt >= cutoff && x.CreatedAt <= before);
        if (beforeId is { } boundaryId)
        {
            var boundary = boundaryId.ToString().ToUpperInvariant();
            rows = rows.Where(x => x.CreatedAt < before || (x.CreatedAt == before &&
                                                            string.Compare(x.Id.ToString().ToUpper(), boundary) < 0));
        }

        if (query.UserId is { } userId) rows = rows.Where(x => x.UserId == userId);
        if (query.From is { } from) rows = rows.Where(x => x.CreatedAt >= from);
        if (query.To is { } to) rows = rows.Where(x => x.CreatedAt <= to);
        if (query.RuleId is { } ruleId)
        {
            var value = ruleId.ToString();
            rows = rows.Where(x => x.MatchesJson.Contains(value));
        }

        if (query.Action is { } action)
        {
            var value = "\"Kind\":" + (int)action;
            rows = rows.Where(x => x.ActionsJson.Contains(value));
        }

        if (query.Trigger is { } trigger)
        {
            var value = "\"Trigger\":" + (int)trigger;
            rows = rows.Where(x => x.MatchesJson.Contains(value));
        }

        var selected = await rows.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .Take(Math.Clamp(query.Limit, 1, 100) + 1).ToArrayAsync(ct);
        return await PageAsync(actorId, selected, before, beforeId, binding, query.Limit, ct);
    }

    private sealed record Cursor(DateTimeOffset Before, Guid Id, string Binding);

    private async Task<AutoModEventPageDto> PageAsync(Guid actorId, IReadOnlyList<AutoModEvent> rows,
        DateTimeOffset before, Guid? beforeId, string binding, int requestedLimit, CancellationToken ct)
    {
        var limit = Math.Clamp(requestedLimit, 1, 100);
        var ordered = rows.Where(x => x.CreatedAt < before || beforeId is null || x.Id.CompareTo(beforeId.Value) < 0)
            .Take(limit + 1).ToArray();
        var chosen = ordered.Take(limit).ToArray();
        var events = await MapEventsAsync(actorId, chosen, ct);
        var next = ordered.Length > limit && chosen.Length > 0
            ? Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
                new Cursor(chosen[^1].CreatedAt, chosen[^1].Id, binding)))
            : null;
        return new AutoModEventPageDto(events, next);
    }

    public async Task<AutoModEventDto> GetEventAsync(Guid actorId, Guid id, CancellationToken ct = default)
    {
        await RequireAsync(actorId, Permission.ManageAutoMod, ct);
        var row = await database.AutoModEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct)
                  ?? throw new AutoModException("AutoModEventNotFound");
        var settings = await database.ServerSettings.AsNoTracking().SingleOrDefaultAsync(ct);
        if (row.CreatedAt < DataRetentionPolicy.Cutoff(clock.GetUtcNow(), settings?.LogRetentionDays ?? 30))
            throw new AutoModException("AutoModEventNotFound");
        return await MapEventAsync(actorId, row, ct);
    }

    public async Task<AutoModEventDto> ReviewEventAsync(SessionPrincipal actor, Guid id,
        AutoModFalsePositiveRequest request, CancellationToken ct = default)
    {
        await using var tx = await database.BeginChannelMutationAsync(ct);
        await SessionMutationAccess.RequireAsync(database, actor, clock, ct);
        await RequireAsync(actor.UserId, Permission.ManageAutoMod, ct);
        var hash = Hash(new { id, request });
        if (await ReceiptAsync(actor.UserId, request.RequestId, "EventReview", hash, ct) is not null)
            return await GetEventAsync(actor.UserId, id, ct);
        var row = await database.AutoModEvents.SingleOrDefaultAsync(x => x.Id == id, ct)
                  ?? throw new AutoModException("AutoModEventNotFound");
        if (row.Version != request.ExpectedVersion) throw new AutoModException("Conflict", currentVersion: row.Version);
        row.Review(request.ExpectedVersion, request.FalsePositive, request.Comment);
        AddReceipt(actor.UserId, request.RequestId, "EventReview", hash, true);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await MapEventAsync(actor.UserId, row, ct);
    }

    public async Task<MemberTimeoutDto> GetTimeoutAsync(Guid actorId, Guid userId, CancellationToken ct = default)
    {
        if (actorId != userId) await RequireAsync(actorId, Permission.ModerateMembers, ct);
        var timeout = await database.MemberTimeouts.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == userId, ct);
        return MapTimeout(userId, timeout, clock.GetUtcNow());
    }

    public async Task<MemberTimeoutDto> SetTimeoutAsync(SessionPrincipal actor, Guid userId,
        MemberTimeoutRequest request, CancellationToken ct = default)
    {
        MemberTimeoutDto result;
        MemberModerationNoticeKind? noticeKind;
        await using (var tx = await database.BeginChannelMutationAsync(ct))
        {
            await SessionMutationAccess.RequireAsync(database, actor, clock, ct, otherUserId: userId);
            await RequireAsync(actor.UserId, Permission.ModerateMembers, ct);
            await new AdministrationProtection(database).RequireAsync(actor.UserId, userId, ct: ct);
            if (!await database.Users.AnyAsync(x => x.Id == userId && !x.IsAnonymized, ct))
                throw new AutoModException("ProfileNotFound");
            var hash = Hash(new { userId, request });
            var replay = await ReceiptAsync(actor.UserId, request.RequestId, "Timeout", hash, ct);
            if (replay is not null) return JsonSerializer.Deserialize<MemberTimeoutDto>(replay)!;
            var timeout = await database.MemberTimeouts.SingleOrDefaultAsync(x => x.UserId == userId, ct);
            if (timeout is null) database.MemberTimeouts.Add(timeout = new MemberTimeout(userId));
            if (timeout.Version != request.ExpectedVersion)
                throw new AutoModException("Conflict", currentVersion: timeout.Version);
            var now = clock.GetUtcNow();
            var before = MapTimeout(userId, timeout, now);
            timeout.Change(request.ExpiresAt, request.Reason, "Manual", now, request.ExpectedVersion);
            result = MapTimeout(userId, timeout, now);
            noticeKind = (before.ExpiresAt, result.ExpiresAt) switch
            {
                (not null, null) => MemberModerationNoticeKind.TimeoutLifted,
                (var previous, not null) when previous != result.ExpiresAt || before.Reason != result.Reason =>
                    MemberModerationNoticeKind.TimeoutApplied,
                _ => null
            };
            AddReceipt(actor.UserId, request.RequestId, "Timeout", hash, result);
            await AutoModDeliveryQueue.EnqueueTimeoutAsync(database, userId, now, ct);
            await database.SaveChannelChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        if (noticeKind is { } action)
            await (realtime?.NotifyModerationAsync(userId,
                new MemberModerationNotice(request.RequestId, [action]), CancellationToken.None) ?? Task.CompletedTask);
        return result;
    }

    public static MemberTimeoutDto MapTimeout(Guid userId, MemberTimeout? timeout, DateTimeOffset now)
    {
        return new MemberTimeoutDto(userId, timeout?.IsActive(now) == true ? timeout.ExpiresAt : null,
            timeout?.IsActive(now) == true ? timeout.Reason : null,
            timeout?.IsActive(now) == true ? timeout.Source : null, timeout?.Version ?? 0);
    }

    private async Task<AutoModEventDto> MapEventAsync(Guid actorId, AutoModEvent row, CancellationToken ct)
    {
        return (await MapEventsAsync(actorId, [row], ct))[0];
    }

    private async Task<IReadOnlyList<AutoModEventDto>> MapEventsAsync(Guid actorId, AutoModEvent[] rows,
        CancellationToken ct)
    {
        if (rows.Length == 0) return [];
        // Rights and channel kinds belong to this response only. Reuse a caller's mutation
        // transaction; ordinary journal requests get a fresh snapshot on every invocation.
        await using var transaction = database.Database.CurrentTransaction is null
            ? await database.BeginReadSnapshotAsync(ct)
            : null;
        var channelIds = rows.Select(row => row.ChannelId).Distinct().ToArray();
        var forumPosts = (await database.Channels.AsNoTracking()
            .Where(channel => channelIds.Contains(channel.Id) && channel.Type == ChannelType.ForumPost)
            .Select(channel => channel.Id).ToArrayAsync(ct)).ToHashSet();
        var access = await authorization.GetEffectiveBatchAsync([actorId], channelIds, ct);
        var result = rows.Select(row =>
        {
            var permissions = access.GetEffective(actorId, row.ChannelId);
            var hidden = !permissions.Has(Permission.ViewChannel) ||
                         (forumPosts.Contains(row.ChannelId) && !permissions.Has(Permission.ReadForumHistory));
            return new AutoModEventDto(row.Id, row.CreatedAt, row.UserId, row.ChannelId, row.EventType, row.RequestId,
                row.MessageId, row.Blocked, JsonSerializer.Deserialize<AutoModMatchDto[]>(row.MatchesJson)!,
                JsonSerializer.Deserialize<AutoModActionResultDto[]>(row.ActionsJson)!, hidden ? null : row.Content,
                hidden, row.FalsePositive, row.Comment, row.Version);
        }).ToArray();
        if (transaction is not null) await transaction.CommitAsync(ct);
        return result;
    }

    private Task RequireAsync(Guid actorId, Permission permission, CancellationToken ct)
    {
        return new ChannelAuthorizationService(authorization).RequireServerAsync(actorId, permission, ct);
    }

    private Task<int> LockSettingsAsync(CancellationToken ct)
    {
        return database.AutoModSettings.Where(x => x.Id == 1)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Version, x => x.Version), ct);
    }

    /// <summary>Holds the policy stable through publication without serializing independent MariaDB writers.</summary>
    internal static async Task LockPublicationSettingsAsync(RokatDbContext database, CancellationToken ct)
    {
        if (database.Database.IsSqlite())
            await database.AutoModSettings.Where(x => x.Id == 1)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Version, x => x.Version), ct);
        else
            await database.Database.SqlQueryRaw<int>(
                "SELECT `Id` AS `Value` FROM `AutoModSettings` WHERE `Id` = 1 LOCK IN SHARE MODE").LoadAsync(ct);
    }

    private async Task<string?> ReceiptAsync(Guid actorId, Guid requestId, string operation, string hash,
        CancellationToken ct)
    {
        if (requestId == Guid.Empty) throw new AutoModException("AutoModInvalid");
        var row = await database.AutoModReceipts.AsNoTracking().SingleOrDefaultAsync(x =>
            x.ActorId == actorId && x.RequestId == requestId, ct);
        if (row is null) return null;
        if (row.Operation != operation || row.PayloadHash != hash) throw new AutoModException("Conflict");
        return row.ResultJson;
    }

    private void AddReceipt(Guid actor, Guid request, string operation, string hash, object result)
    {
        database.AutoModReceipts.Add(new AutoModReceipt(actor, request, operation, hash,
            JsonSerializer.Serialize(result),
            clock.GetUtcNow()));
    }

    private static string Hash(object value)
    {
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    }

    private static AutoModDefinition Definition(AutoModRuleWriteRequest request)
    {
        return AutoModMapping.ToDomain(request);
    }

    private static AutoModActionDto[] ConvertActions(IReadOnlyList<AutoModAction> actions)
    {
        return [.. actions.Select(AutoModMapping.ToContract)];
    }

    private static AutoModRuleDto Map(AutoModRule rule)
    {
        var d = rule.Definition();
        return new AutoModRuleDto(rule.Id, rule.Name, rule.Version, (Contracts.Channels.AutoModTrigger)rule.Trigger,
            rule.Enabled,
            rule.CreatedBy, rule.CreatedAt, rule.UpdatedAt, d.Keywords, d.RegexPatterns, d.AllowList,
            d.ExemptRoleIds, d.ExemptChannelIds, ConvertActions(d.Actions),
            AutoModMapping.ToContract(d.Spam), AutoModMapping.ToContract(d.Mentions));
    }

    private static AutoModSettingsDto Map(AutoModSettings settings)
    {
        return new AutoModSettingsDto(settings.Enabled, settings.Version);
    }
}
