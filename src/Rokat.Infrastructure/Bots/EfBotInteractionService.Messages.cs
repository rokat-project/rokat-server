using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Domain.Bots;
using Rokat.Infrastructure.Channels;
using Permission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Infrastructure.Bots;

/// <summary>Publishes autonomous typed messages and persistent controls through the installation's current channel boundary.</summary>
public sealed partial class EfBotInteractionService
{
    public Task<BotMessageDto> SendMessageAsync(BotPrincipal actor, Guid channelId,
        BotMessageSendRequest request, CancellationToken ct = default)
    {
        return SendMessageCoreAsync(actor, channelId, request, initialResponse: false, ct);
    }

    private async Task<BotMessageDto> SendMessageCoreAsync(BotPrincipal actor, Guid channelId,
        BotMessageSendRequest request, bool initialResponse, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || request.Message is null || request.ReplyToMessageId == Guid.Empty ||
            request.Visibility is not (null or "Private" or "Public"))
            throw Error("InvalidRequest", "A typed message and request ID are required.");
        using var fileLease = await Application.Files.FileReferenceGate.EnterAsync(ct);
        await using var tx = await database.BeginChannelMutationAsync(ct);
        await access.RequireRuntimeAsync(actor, ct);
        var installation = await LockInstallationAsync(actor.InstallationId, ct);
        BotInteraction? addressed = null;
        if (request.InteractionId is { } interactionId)
        {
            addressed = await database.BotInteractions.SingleOrDefaultAsync(
                            x => x.Id == interactionId && x.InstallationId == installation.Id &&
                                 x.ChannelId == channelId && x.ExpiresAt > clock.GetUtcNow(), ct)
                        ?? throw Error("BotInteractionNotFound", "The addressed command was not found.");
            if (!await IsStillAuthorizedAsync(addressed, installation, ct))
                throw Error("BotInteractionCancelled", "The command lost authorization.");
        }

        var publicResponse = request.Visibility == "Public" ||
                             (request.Visibility is null && (addressed is null || addressed.IsPublic));
        switch (addressed?.IsPublic, publicResponse)
        {
            case (null, false) or (false, true):
                throw Error("BotPermissionNotGranted",
                    "A private response requires an addressed public callback or private command.");
        }
        if (addressed is { HasSelectedText: true, AllowSelectedTextPublication: false } && publicResponse)
            throw Error("BotSelectedTextPublicationDenied",
                "Publishing a response to selected private text requires explicit consent.");
        RequirePrivateInputPublication(addressed, publicResponse);
        if (publicResponse) await RequireInstallationMessageChannelAsync(installation, channelId, ct);
        var hash = Hash(JsonSerializer.Serialize(request, Json));
        var operation = addressed is null ? $"SendRich:{channelId:D}" :
            initialResponse ? $"Respond:{addressed.Id:D}" : $"SendAddressed:{addressed.Id:D}";
        var prior = await ReadReceiptAsync<BotMessageDto>(actor.UserId, request.RequestId, operation, hash, ct);
        if (prior is not null)
        {
            await tx.CommitAsync(ct);
            return prior;
        }

        if (initialResponse) addressed!.RequireInitialResponse();
        addressed?.RequireResponseTime(clock.GetUtcNow());
        if (addressed is not null && !publicResponse)
        {
            await _privateMessages.Mutation.WaitAsync(ct);
            try
            {
                var entry = await PreparePrivateMessageAsync(installation, addressed, request, operation, hash,
                    initialResponse, ct);
                await tx.CommitAsync(ct);
                _privateMessages.Put(entry.Result, entry.Attachments, entry.ExpiresAt);
                var reply = PrivateDto(entry);
                _privateMessages.PutReceipt(actor.UserId, request.RequestId, reply, entry.ExpiresAt);
                return reply;
            }
            finally
            {
                _privateMessages.Mutation.Release();
            }
        }

        BotContentValidation.Validate(request.Message, Permissions(installation));
        await LockInteractionChannelAsync(channelId, ct);
        if (request.ReplyToMessageId is { } replyId)
            if (!Permissions(installation).Contains(BotPermissions.MessagesRead) || !await database.Messages
                    .AsNoTracking().AnyAsync(x => x.Id == replyId && x.ChannelId == channelId && !x.IsDeleted, ct))
                throw Error("MessageNotFound", "The reply target is unavailable.");
        BotInteractionResult result;
        if (addressed is not null)
        {
            result = await CreateResultAsync(installation, addressed, request.RequestId, request.Message, ct,
                request.ReplyToMessageId);
            RecordAddressedMessage(addressed, request, hash, result.PublicMessageId, initialResponse);
        }
        else
        {
            result = new BotInteractionResult(Guid.NewGuid(), Guid.Empty, installation.Id, channelId, actor.UserId,
                true,
                JsonSerializer.Serialize(request.Message, Json), clock.GetUtcNow(),
                Guid.NewGuid());
            database.BotInteractionResults.Add(result);
            await PublishRichResultAsync(installation, channelId, result, request.RequestId, request.Message,
                result.PublicMessageId!.Value, ct, request.ReplyToMessageId);
        }

        await database.SaveChannelChangesAsync(ct);
        var dto = await ResultDtoAsync(result, ct);
        if (addressed is not null) await AppendEventAsync(addressed, installation, ct);
        AddReceipt(actor.UserId, request.RequestId, operation, hash, dto);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        return dto;
    }

    private void RecordAddressedMessage(BotInteraction interaction, BotMessageSendRequest request, string hash,
        Guid? publicMessageId, bool initialResponse)
    {
        var summary = BotContentValidation.Summary(request.Message);
        if (initialResponse)
            interaction.Complete(request.RequestId, hash, summary, null, publicMessageId, clock.GetUtcNow());
        else
            interaction.RecordMessage(summary, publicMessageId, clock.GetUtcNow());
    }

    private async Task RequireInstallationMessageChannelAsync(BotInstallation installation, Guid channelId,
        CancellationToken ct)
    {
        if (!Permissions(installation).Contains(BotPermissions.MessagesSend) ||
            !await BotResourceAccess.ChannelAllowedAsync(database, installation, channelId, ct))
            throw Error("BotPermissionNotGranted", "Sending messages is outside the current grant.");
        var channel = await database.Channels.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == channelId && x.ArchivedAt == null, ct);
        if (channel?.Type is not (ChannelType.Text or ChannelType.ForumPost))
            throw Error("ChannelNotFound", "The channel is unavailable.");

        var permissions = await authorization.GetEffectiveAsync(installation.BotProfileId, channelId, ct);
        var send = channel.Type == ChannelType.ForumPost
            ? Permission.SendForumReplies | Permission.ReadForumHistory
            : Permission.SendMessages;
        if (!permissions.Has(Permission.ViewChannel | send))
            throw Error("Forbidden", "The channel does not permit publication.");
    }

    public async Task<BotMessageDto> EditMessageAsync(BotPrincipal actor, Guid channelId, Guid messageId,
        BotMessageEditRequest request, CancellationToken ct = default)
    {
        if (request.RequestId == Guid.Empty || request.Message is null)
            throw Error("InvalidRequest", "A message and request ID are required.");
        using var fileLease = await Application.Files.FileReferenceGate.EnterAsync(ct);
        await using var tx = await database.BeginChannelMutationAsync(ct);
        await access.RequireRuntimeAsync(actor, ct);
        var installation = await LockInstallationAsync(actor.InstallationId, ct);
        var row = await FindOwnedMessageAsync(installation, channelId, messageId, ct)
                  ?? throw Error("MessageNotFound", "The bot message was not found.");
        if (!row.IsPublic) return await MutatePrivateMessageAsync(installation, row, request, null, tx, ct);
        var hash = Hash(JsonSerializer.Serialize(request, Json));
        var operation = $"EditMessage:{messageId:D}";
        var prior = await ReadReceiptAsync<BotMessageDto>(actor.UserId, request.RequestId, operation, hash, ct);
        if (prior is not null)
        {
            await tx.CommitAsync(ct);
            return prior;
        }

        BotContentValidation.Validate(request.Message, Permissions(installation));
        row.Edit(request.ExpectedVersion, JsonSerializer.Serialize(request.Message, Json));
        database.BotResultAttachments.RemoveRange(await database.BotResultAttachments.Where(x => x.ResultId == row.Id)
            .ToArrayAsync(ct));
        if (row.PublicMessageId is { } publicId)
        {
            var message = await database.Messages.SingleOrDefaultAsync(x => x.Id == publicId && !x.IsDeleted, ct)
                          ?? throw Error("MessageNotFound", "The bot message was deleted.");
            message.Edit(BotContentValidation.Summary(request.Message), clock.GetUtcNow(),
                request.Message.AttachmentIds?.Count > 0, request.Message.UseMarkdown);
            message.AttachBotContent(installation.Id, row.Id, row.ComponentRevision, row.MessageJson);
            message.SetMentions(await BotMentionResolver.ResolveAsync(database, authorization, channelId,
                message.Content, request.Message.AllowedMentions,
                Permissions(installation).Contains(BotPermissions.MentionsSend), enabled: true, ct: ct));
            database.MessageAttachments.RemoveRange(await database.MessageAttachments
                .Where(x => x.MessageId == publicId).ToArrayAsync(ct));
            await database.SaveChannelChangesAsync(ct);
            await ValidateRichFilesAsync(installation, channelId, request.Message, publicId, ct, row.Id);
            // The durable event projects attachment links from the database, including newly added ones.
            await database.SaveChannelChangesAsync(ct);
            await AppendRichMessageEventAsync(await database.Channels.SingleAsync(x => x.Id == channelId, ct), message,
                ChannelEventType.MessageEdited, ct);
        }
        else
        {
            await database.SaveChannelChangesAsync(ct);
            await ValidateRichFilesAsync(installation, channelId, request.Message, null, ct, row.Id);
        }

        await database.SaveChannelChangesAsync(ct);
        var dto = await ResultDtoAsync(row, ct);
        AddReceipt(actor.UserId, request.RequestId, operation, hash, dto);
        await NotifyMessageChangeAsync(row, installation, ct);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        return dto;
    }

    public async Task<BotMessageDto> DeleteMessageAsync(BotPrincipal actor, Guid channelId, Guid messageId,
        BotMessageDeleteRequest request, CancellationToken ct = default)
    {
        if (request.RequestId == Guid.Empty) throw Error("InvalidRequest", "RequestId is required.");
        using var fileLease = await Application.Files.FileReferenceGate.EnterAsync(ct);
        await using var tx = await database.BeginChannelMutationAsync(ct);
        await access.RequireRuntimeAsync(actor, ct);
        var installation = await LockInstallationAsync(actor.InstallationId, ct);
        var row = await FindOwnedMessageAsync(installation, channelId, messageId, ct);
        if (row is { IsPublic: false }) return await MutatePrivateMessageAsync(installation, row, null, request, tx, ct);
        var hash = Hash(JsonSerializer.Serialize(request, Json));
        var operation = $"DeleteMessage:{messageId:D}";
        var prior = await ReadReceiptAsync<BotMessageDto>(actor.UserId, request.RequestId, operation, hash, ct);
        if (prior is not null)
        {
            // Maintenance prunes deleted public results before their receipts expire. The receipt key
            // omits the channel, so verify ownership and channel against the preserved message.
            if (row is null && (prior is not { Visibility: "Public", Deleted: true, PublicMessageId: { } deletedId } ||
                !await database.Messages.AsNoTracking().AnyAsync(x => x.Id == deletedId && x.IsDeleted &&
                    x.ChannelId == channelId && x.BotInstallationId == installation.Id && x.BotSourceId == prior.Id, ct)))
                throw Error("MessageNotFound", "The bot message was not found.");
            await tx.CommitAsync(ct);
            return prior;
        }

        if (row is null) throw Error("MessageNotFound", "The bot message was not found.");
        row.Delete(request.ExpectedVersion);
        database.BotResultAttachments.RemoveRange(await database.BotResultAttachments.Where(x => x.ResultId == row.Id)
            .ToArrayAsync(ct));
        if (row.PublicMessageId is { } publicId)
        {
            var message = await database.Messages.SingleAsync(x => x.Id == publicId, ct);
            if (!message.IsDeleted)
            {
                message.Delete(clock.GetUtcNow());
                await AppendRichMessageEventAsync(await database.Channels.SingleAsync(x => x.Id == channelId, ct),
                    message, ChannelEventType.MessageDeleted, ct);
            }
        }

        await database.SaveChannelChangesAsync(ct);
        var dto = await ResultDtoAsync(row, ct);
        AddReceipt(actor.UserId, request.RequestId, operation, hash, dto);
        await NotifyMessageChangeAsync(row, installation, ct);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        return dto;
    }

    private async Task<BotInteractionResult?> FindOwnedMessageAsync(BotInstallation installation, Guid channelId,
        Guid id, CancellationToken ct)
    {
        if (!await BotResourceAccess.ChannelAllowedAsync(database, installation, channelId, ct))
            throw Error("Forbidden", "The message channel is unavailable.");
        await LockInteractionChannelAsync(channelId, ct);
        var row = _privateMessages.Find(id, clock.GetUtcNow())?.Result ??
                  await database.BotInteractionResults.SingleOrDefaultAsync(
                      x => (x.Id == id || x.PublicMessageId == id) && x.InstallationId == installation.Id &&
                           x.ChannelId == channelId, ct);
        if (row is null) return null;
        if (row.InstallationId != installation.Id || row.ChannelId != channelId)
            throw Error("MessageNotFound", "The bot message was not found.");
        if (!row.IsPublic &&
            !await database.BotInteractions.AnyAsync(x => x.Id == row.InteractionId && x.ExpiresAt > clock.GetUtcNow(),
                ct)) throw Error("MessageNotFound", "The private message expired.");
        return row;
    }

    private async Task NotifyMessageChangeAsync(BotInteractionResult row, BotInstallation installation,
        CancellationToken ct)
    {
        if (await database.BotInteractions.SingleOrDefaultAsync(x => x.Id == row.InteractionId, ct) is { } interaction)
            await AppendEventAsync(interaction, installation, ct);
    }
}
