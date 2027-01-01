using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Domain.Media;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Channels;

/// <summary>Applies a channel's structure, voice settings and role overrides in one transaction.</summary>
public sealed partial class SqliteChannelManagementStore
{
    public async Task<TextChannelRecord> UpdateAsync(UpdateChannelCommand command,
        CancellationToken ct = default)
    {
        await using var transaction = await database.BeginChannelMutationAsync(ct);
        if (command.AdministrationSessionId is { } administrationSession)
        {
            command = command with
            {
                ActorId = await AdministrationStoreAccess.RequireAsync(database, administrationSession,
                    ChannelPermission.ManageChannels, TimeProvider.System, ct)
            };
        }
        else
        {
            // Settings precede user/session and channel locks, as in administrative mutations.
            if (!database.Database.IsSqlite())
                await AdministrationStoreAccess.LockSettingsAsync(database, ct);
            if (command.Profile is { } profile)
            {
                if (profile.UserId != command.ActorId) throw new SessionRevokedException();
                await SessionMutationAccess.RequireAsync(database, profile, TimeProvider.System, ct);
            }
        }

        var rules = command.OverwriteChanges;
        var hasRules = rules is { Count: > 0 };
        var protection = new AdministrationProtection(database);
        await database.LockChannelSequenceAsync(command.ChannelId, ct);
        // Authorize each requested operation against the original permissions, before changing any role.
        if (command.VoiceSettings is not null || !hasRules)
            await protection.RequireChannelManagementAsync(command.ActorId, command.ChannelId, ct);
        if (hasRules)
            await protection.RequireAccessManagementAsync(command.ActorId, command.ChannelId, ct);
        var channel = await database.Channels.SingleOrDefaultAsync(x => x.Id == command.ChannelId, ct)
                      ?? throw new TextChannelException("ChannelNotFound", "The channel was not found.");
        var structureChanged = channel.Name != command.Name || channel.ParentId != command.ParentId ||
                               channel.Position != command.Position ||
                               command.IconSpecified && channel.IconKey != command.IconKey;
        if (structureChanged && hasRules && command.VoiceSettings is null)
            await protection.RequireChannelManagementAsync(command.ActorId, channel.Id, ct);
        if (command.VoiceSettings is not null && command.AdministrationSessionId is null)
        {
            var permissions = await new SqliteChannelAuthorizationStore(database)
                .GetEffectiveAsync(command.ActorId, channel.Id, ct);
            if (!permissions.Has(ChannelPermission.ViewChannel) ||
                (!permissions.Has(ChannelPermission.ManageChannels) && !permissions.Has(ChannelPermission.ManageChannel)))
                throw new TextChannelException("Forbidden", "Channel management permission is required.");
        }
        if (hasRules)
        {
            if (channel.IsAfk || channel.Type == ChannelType.ForumPost)
                throw new TextChannelException("Forbidden", "The channel access cannot be configured.");
        }
        EnsureVersion(channel.Version, command.ExpectedVersion);

        var voice = command.VoiceSettings;
        if (voice is not null)
        {
            var ceilings = await Media.VoiceSettingsCeilings.ReadAsync(database, ct);
            var decision = VoiceChannelSettingsPolicy.Evaluate(channel, command.ExpectedVersion,
                voice.MaxParticipants, voice.MicrophoneBitrateKbps, ceilings.Bitrate, ceilings.Participants);
            if (decision != VoiceSettingsDecision.Allowed)
                throw new TextChannelException(decision.ToString(), "The voice settings are invalid or unavailable.");
        }

        var prepared = await PrepareOverwriteChangesAsync(channel.Id, rules, ct);
        var parent = structureChanged ? await GetParentAsync(command.ParentId, ct) : null;
        var auditChanges = structureChanged
            ? await ChannelAuditChanges.CaptureAsync(database, channel, command, parent, ct) : null;
        var voiceChanged = voice is not null &&
                           (channel.MaxParticipants != voice.MaxParticipants ||
                            channel.MicrophoneBitrateKbps != voice.MicrophoneBitrateKbps);
        if (structureChanged)
        {
            ChannelRuleErrors.Apply(() => channel.UpdateDetails(command.Name, command.Position, parent,
                command.IconSpecified, command.IconKey));
            SqliteAuditWriter.Append(database, command.ActorId, "ChannelUpdated", channel.Id, auditChanges);
        }
        if (voiceChanged)
        {
            channel.ConfigureVoiceSettings(voice!.MaxParticipants, voice.MicrophoneBitrateKbps);
            SqliteAuditWriter.Append(database, command.ActorId, "VoiceChannelSettingsChanged", channel.Id);
        }

        var permissionsChanged = false;
        foreach (var change in prepared)
        {
            if (change.Delete)
            {
                if (change.Existing is null) continue;
                database.ChannelRoleOverwrites.Remove(change.Existing);
                SqliteAuditWriter.Append(database, command.ActorId, $"OverwriteDeleted:{change.RoleId:D}",
                    channel.Id, change.RoleName);
            }
            else
            {
                if (change.Existing is { } existing)
                {
                    if (existing.AllowMask == change.Allow && existing.DenyMask == change.Deny) continue;
                    existing.Update(change.Allow, change.Deny);
                }
                else
                    database.ChannelRoleOverwrites.Add(change.NewRule!);
                SqliteAuditWriter.Append(database, command.ActorId, $"OverwriteSet:{change.RoleId:D}",
                    channel.Id, change.RoleName);
            }
            permissionsChanged = true;
        }

        var isAnnouncement = await SqliteChannelEventWriter.IsAnnouncementChannelAsync(database, channel, ct);
        if (structureChanged || voiceChanged)
        {
            // Both events carry the final version after all domain changes.
            if (permissionsChanged)
                SqliteChannelEventWriter.AppendAtCurrentVersion(database, channel, ChannelEventType.PermissionChanged);
            SqliteChannelEventWriter.AppendAtCurrentVersion(database, channel, ChannelEventType.ChannelChanged,
                isAnnouncement);
        }
        else if (permissionsChanged)
            SqliteChannelEventWriter.AppendPermissionChanged(database, channel);

        await database.SaveChannelChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return TextChannelProjection.ForManagement(channel) with
        {
            IsAnnouncement = isAnnouncement,
            UpdatedOverwrites = rules is null ? null : prepared.Where(x => !x.Delete)
                .Select(x => x.Existing ?? x.NewRule!)
                .Select(x => new ChannelOverwriteRecord(x.ChannelId, x.RoleId, x.AllowMask, x.DenyMask, x.Version))
                .ToArray()
        };
    }

    private sealed record PreparedOverwrite(Guid RoleId, string RoleName, ChannelPermission Allow,
        ChannelPermission Deny, bool Delete, ChannelRoleOverwrite? Existing, ChannelRoleOverwrite? NewRule);

    private async Task<IReadOnlyList<PreparedOverwrite>> PrepareOverwriteChangesAsync(Guid channelId,
        IReadOnlyList<ChannelOverwriteUpdate>? rules, CancellationToken ct)
    {
        if (rules is null || rules.Count == 0) return [];
        var ids = rules.Select(x => x.RoleId).ToHashSet();
        if (ids.Count != rules.Count || ids.Contains(Guid.Empty))
            throw new TextChannelException("OverwriteInvalid", "Invalid or duplicate channel access rules.");
        var roles = await database.Roles.AsNoTracking().Where(x => ids.Contains(x.Id))
            .Select(x => new { x.Id, x.Name, x.IncomingWebhookId }).ToDictionaryAsync(x => x.Id, ct);
        var existing = await database.ChannelRoleOverwrites
            .Where(x => x.ChannelId == channelId && ids.Contains(x.RoleId)).ToDictionaryAsync(x => x.RoleId, ct);
        var result = new List<PreparedOverwrite>(rules.Count);
        foreach (var rule in rules)
        {
            if (!roles.TryGetValue(rule.RoleId, out var role))
                throw new TextChannelException("ChannelNotFound", "The channel role was not found.");
            if (role.IncomingWebhookId.HasValue || rule.RoleId == ChannelDefaults.CreatorRoleId)
                throw new TextChannelException("Forbidden", "This role's channel access cannot be configured.");
            var previous = existing.GetValueOrDefault(rule.RoleId);
            if (rule.ExpectedVersion < 0 || (previous?.Version ?? 0) != rule.ExpectedVersion)
                throw new TextChannelException("PermissionRevisionConflict", "The overwrite changed since it was loaded.");
            var delete = (rule.Allow | rule.Deny) == ChannelPermission.None;
            ChannelRoleOverwrite? newRule = null;
            if (!delete)
            {
                try
                {
                    newRule = ChannelRuleErrors.Apply(() =>
                        new ChannelRoleOverwrite(channelId, rule.RoleId, rule.Allow, rule.Deny));
                }
                catch (ArgumentException error)
                {
                    throw new TextChannelException("OverwriteInvalid", error.Message, error);
                }
            }
            result.Add(new(rule.RoleId, role.Name, rule.Allow, rule.Deny, delete, previous, newRule));
        }
        return result;
    }
}
