using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Application.Media;
using Rokat.Contracts;
using Rokat.Infrastructure.Channels;

namespace Rokat.Infrastructure.Bots;

public sealed partial class EfBotResourceService
{
    /// <summary>Deletes an explicitly managed channel and its references with the same protected-content boundary as forum removal.</summary>
    public async Task DeleteChannelAsync(BotPrincipal actor, Guid id, BotResourceMutationRequest request,
        ForumService forums, IMediaSessionStore media, CancellationToken ct)
    {
        var kind = await database.Channels.AsNoTracking().Where(x => x.Id == id).Select(x => (ChannelType?)x.Type)
            .SingleOrDefaultAsync(ct);
        if (kind == ChannelType.Forum || (kind is null && await database.ForumCommandReceipts.AnyAsync(
                x => x.ActorId == actor.UserId && x.RequestId == request.RequestId && x.ForumId == id &&
                     x.RemovedScopesJson != null, ct)))
        {
            await BotResourceAccess.RequireDeletionAsync(database, actor, id, clock, ct);
            await forums.DeleteForumAsync(actor.ToSessionPrincipal(), id,
                new DeleteForumRequest(request.RequestId, request.ExpectedVersion), ct);
            return;
        }

        using var deliveryLease = await TextEventDeliveryGate.EnterAsync(ct);
        using var fileLease = await FileReferenceGate.EnterAsync(ct);
        await MutateAsync<object>(actor, request.RequestId, "channels.manage", id, "channels.delete",
            new { id, request }, async _ =>
            {
                var channel = await RequireChannelAsync(actor, id, request.ExpectedVersion, ct);
                if (await database.Channels.AnyAsync(x => x.ParentId == id, ct)) throw Error("Conflict");
                var owners = await database.Messages.AsNoTracking().Where(x => x.ChannelId == id)
                    .Select(x => x.AuthorId).Distinct().ToArrayAsync(ct);
                var protection = new AdministrationProtection(database);
                await protection.RequireAllAsync(actor.UserId, owners, true, ct);
                await new SqlitePermanentChannelDeletion(database).DeleteAsync(channel, clock.GetUtcNow(), ct);
                return new { Id = id, Deleted = true };
            }, ct);
        await deletionNotifier.DeletedAsync(id, kind?.ToString() ?? "Text", ct);
        await media.ReconcileChannelAsync(id, ct);
    }
}
