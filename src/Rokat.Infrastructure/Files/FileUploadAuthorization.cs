using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Channels;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Bots;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Files;

/// <summary>Checks current publication permissions for an upload, including durable completion recovery.</summary>
public static class FileUploadAuthorization
{
    public static Task RequireActorAsync(RokatDbContext database, BotPrincipal actor, Guid? channelId,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        return BotResourceAccess.RequireAsync(database, actor, "files.write", channelId, null, clock,
            cancellationToken);
    }

    public static async Task RequireActorAsync(RokatDbContext database, SessionPrincipal actor, Guid? channelId,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        if (actor.IsBot)
        {
            await BotResourceAccess.RequireAsync(database, BotPrincipal.FromSession(actor), "files.write", channelId,
                null, clock, cancellationToken);
            return;
        }

        await SessionMutationAccess.RequireAsync(database, actor, clock, cancellationToken);
    }

    public static async Task<bool> HasPermissionAsync(RokatDbContext database, FileUpload upload, Guid userId,
        CancellationToken cancellationToken)
    {
        var authorization = new ChannelAuthorizationService(new SqliteChannelAuthorizationStore(database));
        try
        {
            if (upload.Purpose == FileUploadPurpose.Catalog)
            {
                await authorization.RequireServerAsync(userId, upload.GetRequiredPermissions(), cancellationToken);
                return true;
            }

            if (upload.ChannelId is not { } channelId) return false;
            var channel = await database.Channels.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == channelId, cancellationToken);
            if (channel is null) return false;
            FileUploadSpecification.RequireChannel(upload.Purpose, channel);
            if (channel.Type != ChannelType.ForumPost)
                return (await authorization.GetEffectiveAsync(userId, channelId, cancellationToken))
                    .Has(FileUploadSpecification.RequiredPermissionsFor(upload.Purpose, channel.Type));

            var post = await database.ForumPosts.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == channelId, cancellationToken);
            if (post is null || post.ArchivedAt.HasValue || await database.Channels.AsNoTracking()
                    .AnyAsync(x => x.Id == post.ForumId && x.ArchivedAt != null, cancellationToken)) return false;

            var permissions = await authorization.GetEffectiveAsync(userId, channelId, cancellationToken);
            return permissions.Has(FileUploadSpecification.RequiredPermissionsFor(upload.Purpose, channel.Type)) &&
                   post.AllowsReplyFrom(permissions.Permissions);
        }
        catch (Exception exception) when (exception is TextChannelException or ChannelRuleException)
        {
            return false;
        }
    }

    public static async Task RequireCurrentPermissionsAsync(RokatDbContext database, FileUpload upload,
        CancellationToken cancellationToken)
    {
        if (!await HasPermissionAsync(database, upload, upload.UserId, cancellationToken))
            throw new TextChannelException("Forbidden", "The upload is no longer permitted.");
    }
}
