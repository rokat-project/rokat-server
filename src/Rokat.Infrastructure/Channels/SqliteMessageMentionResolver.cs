using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Domain.Bots;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Resolves user, role and @all mentions to a snapshot of profiles permitted to read the channel.</summary>
internal sealed class SqliteMessageMentionResolver(
    RokatDbContext database,
    IChannelAuthorizationStore authorization)
{
    public async Task<MessageMentions> ResolveAsync(Guid channelId, string content,
        CancellationToken cancellationToken, bool allowMassMentions = true, MessageMentionAllowance? allowance = null)
    {
        if (!MessageMentionPolicy.HasCandidate(content)) return MessageMentions.Empty;
        var directory = await database.Users.AsNoTracking()
            .Where(user => database.ProfileCredentials.Any(credential => credential.UserId == user.Id) ||
                           user.BotInstallationId != null && database.BotInstallations.Any(bot =>
                               bot.Id == user.BotInstallationId && bot.State != BotInstallationState.Deleted))
            .Select(user => new { user.Id, user.DisplayName, user.BotInstallationId }).ToArrayAsync(cancellationToken);
        var profiles = directory.Where(profile => profile.BotInstallationId == null).ToArray();
        var roles = await database.Roles.AsNoTracking().Select(role => new { role.Id, role.Name })
            .ToArrayAsync(cancellationToken);
        var names = profiles.Select(profile => profile.DisplayName).Concat(roles.Select(role => role.Name))
            .ToArray();
        var matches = MessageMentionPolicy.FindMentions(content, names);
        var mentionedNames = matches.Select(match => match.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mentionsAll = allowMassMentions && (allowance?.Everyone ?? true) &&
                          MessageMentionPolicy.FindMentions(content, ["all"]).Count > 0;
        // Bots appear in member suggestions and can own links, but never change notification resolution.
        var linkMatches = profiles.Length == directory.Length
            ? matches
            : MessageMentionPolicy.FindMentions(content,
                [.. directory.Select(profile => profile.DisplayName), .. roles.Select(role => role.Name)]);
        if (linkMatches.Count == 0 && !mentionsAll) return MessageMentions.Empty;
        var recipients = profiles.Where(profile =>
                mentionedNames.Contains(profile.DisplayName) && (allowance?.AllowsProfile(profile.Id) ?? true))
            .Select(profile => profile.Id).ToHashSet();
        var mentionedRoles = roles.Where(role =>
                allowMassMentions && (allowance?.AllowsRole(role.Id) ?? true) && mentionedNames.Contains(role.Name))
            .Select(role => role.Id).ToArray();
        if (mentionsAll || mentionedRoles.Contains(ChannelDefaults.EveryoneRoleId))
        {
            recipients.UnionWith(profiles.Select(profile => profile.Id));
        }
        else if (mentionedRoles.Length > 0)
        {
            var memberships = await database.UserRoles.AsNoTracking()
                .Where(membership => Enumerable.Contains(mentionedRoles, membership.RoleId))
                .Select(membership => membership.UserId).ToArrayAsync(cancellationToken);
            var existingProfiles = profiles.Select(profile => profile.Id).ToHashSet();
            recipients.UnionWith(memberships.Where(existingProfiles.Contains));
        }

        var linkNames = linkMatches.Select(match => match.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var namedProfiles = directory.Where(profile => linkNames.Contains(profile.DisplayName)).ToArray();
        var readers = namedProfiles.Where(profile => allowance?.AllowsProfile(profile.Id) ?? true)
            .Select(profile => profile.Id).ToHashSet();
        readers.UnionWith(recipients);
        if (readers.Count == 0) return MessageMentions.Empty;
        var permissions = await authorization.GetEffectiveBatchAsync((Guid[])[.. readers], [channelId],
            cancellationToken);
        readers.RemoveWhere(id => !permissions.GetEffective(id, channelId).Has(ChannelPermission.ViewChannel));
        recipients.IntersectWith(readers);
        var references = MessageMentionPolicy.BindProfiles(linkMatches,
            namedProfiles.Select(profile => (profile.DisplayName, profile.Id)), roles.Select(role => role.Name),
            readers, allowance);
        return new MessageMentions([.. recipients], references);
    }
}
