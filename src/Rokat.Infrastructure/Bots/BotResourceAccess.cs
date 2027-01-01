using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Channels;
using Rokat.Application.Security;
using Rokat.Domain.Bots;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Bots;

/// <summary>Revalidates independent installation permissions, explicit channel access and live sessions at the transaction boundary.</summary>
public static class BotResourceAccess
{
    public static async Task<BotInstallation> RequireAsync(RokatDbContext database, BotPrincipal actor,
        string scope, Guid? channelId, string? action, TimeProvider clock, CancellationToken ct)
    {
        var installation = await RequireSessionAsync(database, actor, clock,
            "The bot session or runtime lease is no longer valid.", ct);
        var required = PermissionFor(scope, action ?? scope);
        if ((required.Length > 0 &&
             !(JsonSerializer.Deserialize<string[]>(installation.PermissionsJson) ?? []).Contains(required,
                 StringComparer.Ordinal)) ||
            (channelId is { } id && !await ChannelAllowedAsync(database, installation, id, ct)))
            throw new TextChannelException("BotPermissionNotGranted",
                "The integration has no permission for this operation.");
        return installation;
    }

    /// <summary>Checks an installation read in the current transaction against the session's grant.</summary>
    internal static BotInstallation RequireActiveGrant(BotInstallation? installation, BotPrincipal actor,
        string invalidCredentialsMessage)
    {
        return installation is { State: BotInstallationState.Active } &&
               installation.AuthorizationGeneration == actor.AuthorizationGeneration
            ? installation
            : throw new TextChannelException("BotCredentialsInvalid", invalidCredentialsMessage);
    }

    /// <summary>Reads the live machine session under the caller's mutation locks without conflating resource policies.</summary>
    internal static async Task<BotInstallation> RequireSessionAsync(RokatDbContext database, BotPrincipal actor,
        TimeProvider clock, string invalidCredentialsMessage, CancellationToken ct)
    {
        if (database.Database.CurrentTransaction is not null)
        {
            await SessionMutationAccess.LockUsersAsync(database, [actor.UserId], ct);
            await database.BotInstallations.Where(x => x.Id == actor.InstallationId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Version, x => x.Version), ct);
        }

        var installation = await database.BotInstallations.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == actor.InstallationId && x.BotProfileId == actor.UserId, ct);
        var session = await database.BotSessions.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == actor.SessionId && x.InstallationId == actor.InstallationId, ct);
        var active = RequireActiveGrant(installation, actor, invalidCredentialsMessage);
        if (session is null || session.AuthorizationGeneration != actor.AuthorizationGeneration ||
            session.RevokedAt is not null ||
            session.ExpiresAt <= clock.GetUtcNow() || session.ApplicationLeaseExpiresAt is null ||
            session.ApplicationLeaseExpiresAt <= clock.GetUtcNow())
            throw new TextChannelException("BotCredentialsInvalid", invalidCredentialsMessage);
        return active;
    }

    public static async Task<BotInstallation> RequireDeletionAsync(RokatDbContext database, BotPrincipal actor,
        Guid channelId, TimeProvider clock, CancellationToken ct)
    {
        var installation = await RequireAsync(database, actor, "channels.manage", null, "channels.delete", clock, ct);
        if (!await ChannelAllowedAsync(database, installation, channelId, ct) &&
            (await database.Channels.AnyAsync(x => x.Id == channelId, ct) ||
             !await database.BotCreatedResources.AnyAsync(
                 x => x.InstallationId == actor.InstallationId && x.ResourceId == channelId && x.Kind == "Channel",
                 ct)))
            throw new TextChannelException("BotPermissionNotGranted",
                "The deleted resource is not available to this bot.");
        return installation;
    }

    public static async Task RequireDeletionMutationAsync(RokatDbContext database, SessionPrincipal actor,
        Guid channelId, TimeProvider clock, CancellationToken ct)
    {
        if (!actor.IsBot)
        {
            await SessionMutationAccess.RequireAsync(database, actor, clock, ct);
            return;
        }

        await RequireDeletionAsync(database, BotPrincipal.FromSession(actor), channelId, clock, ct);
    }

    public static async Task RequireMutationAsync(RokatDbContext database, SessionPrincipal actor, Guid channelId,
        string scope, string action, TimeProvider clock, CancellationToken ct)
    {
        if (!actor.IsBot)
        {
            await SessionMutationAccess.RequireAsync(database, actor, clock, ct);
            return;
        }

        _ = await RequireAsync(database, BotPrincipal.FromSession(actor), scope, channelId, action, clock, ct);
    }

    public static Task<IReadOnlyList<Contracts.BotSelectedFileDto>> GrantSelectedFilesAsync(RokatDbContext database,
        BotInstallation installation, BotInteraction interaction, IReadOnlyCollection<Guid> uploadIds,
        CancellationToken ct)
    {
        return BotSelectedFiles.GrantAsync(database, installation, interaction, uploadIds, ct);
    }

    public static async Task<bool> ChannelAllowedAsync(RokatDbContext database, BotInstallation installation,
        Guid channelId, CancellationToken ct)
    {
        var channels = JsonSerializer.Deserialize<Guid[]>(installation.ChannelsJson) ?? [];
        if (channels.Contains(channelId)) return true;
        var channel = await database.Channels.AsNoTracking().Where(x => x.Id == channelId)
            .Select(x => new { x.Type, x.ParentId }).SingleOrDefaultAsync(ct);
        if (channel is null) return false;
        if (channel.Type == ChannelType.ForumPost && channel.ParentId is { } forumId)
            return await ChannelAllowedAsync(database, installation, forumId, ct);
        return false;
    }

    private static string PermissionFor(string permission, string action)
    {
        return action switch
        {
            "channels.read" or "commands.handle" or "files.selected.read" => "",
            "channels.create" => "channels.create",
            "channels.delete" => "channels.delete",
            "channels.overwrites" => "channels.permissions",
            "channels.edit" or "channels.move" or "channels.archive" or "channels.restore" or "channels.settings" =>
                "channels.edit",
            "members.timeout" or "members.untimeout" => "members.timeout",
            "members.kick" => "members.kick",
            "members.ban" or "members.unban" => "members.ban",
            "members.mute" or "members.unmute" or "members.move" => "voice.moderate",
            "roles.remove" or "roles.read" => "roles.assign",
            "polls.close" => permission == "polls.create" ? "polls.create" : "polls.manage",
            "pins.set" or "pins.unset" => "pins.manage",
            "forums.read" => "messages.read",
            "forums.write" => "messages.send",
            "forums.manage" => "messages.moderate",
            "messages.format" or "messages.rich" => "messages.send",
            "forums.reply" => "messages.send",
            _ => permission
        };
    }
}
