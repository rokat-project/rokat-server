using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Bots;
using Rokat.Infrastructure.Channels;

namespace Rokat.Infrastructure.Bots;

/// <summary>Commits only private operation metadata to SQL and publishes bodies to volatile storage after commit.</summary>
public sealed partial class EfBotInteractionService
{
    private static BotMessageDto PrivateDto(BotPrivateMessageStore.Entry entry)
    {
        return new BotMessageDto(entry.Result.Id,
            entry.Result.InteractionId, "Private",
            entry.Result.Deleted
                ? new BotMessageContentDto()
                : JsonSerializer.Deserialize<BotMessageContentDto>(entry.Result.MessageJson, Json)!,
            entry.Result.Version, entry.Result.CreatedAt, Deleted: entry.Result.Deleted,
            Attachments: entry.Result.Deleted
                ? []
                : entry.Attachments.Select(x =>
                    new FileAttachmentDto(x.FileId, x.Name, x.Size, x.ContentType)).ToArray());
    }

    private async Task<BotPrivateMessageStore.Entry> PreparePrivateMessageAsync(BotInstallation installation,
        BotInteraction interaction, BotMessageSendRequest request, string operation, string hash,
        bool initialResponse, CancellationToken ct)
    {
        _privateMessages.RequireCapacity(clock.GetUtcNow());
        _privateMessages.RequireReceiptCapacity(clock.GetUtcNow());
        BotContentValidation.Validate(request.Message, Permissions(installation));
        var result = new BotInteractionResult(Guid.NewGuid(), interaction.Id, installation.Id,
            interaction.ChannelId, interaction.UserId, false, JsonSerializer.Serialize(request.Message, Json),
            clock.GetUtcNow(), null);
        result.SetOperationContext(interaction.OperationId);
        var attachments = await ValidateRichFilesAsync(installation, interaction.ChannelId, request.Message,
            null, ct, result.Id, interaction);
        RecordAddressedMessage(interaction, request, hash, null, initialResponse);
        // Events and receipts contain identities and state, never the private body or file capabilities.
        await AppendEventAsync(interaction, installation, ct, true);
        var entry = new BotPrivateMessageStore.Entry(result, attachments, interaction.ExpiresAt);
        var dto = PrivateDto(entry);
        AddReceipt(installation.BotProfileId, request.RequestId, operation, hash,
            dto with { Message = new BotMessageContentDto(), Attachments = null });
        await database.SaveChannelChangesAsync(ct);
        return entry;
    }

    private async Task<BotMessageDto> MutatePrivateMessageAsync(BotInstallation installation,
        BotInteractionResult source, BotMessageEditRequest? edit, BotMessageDeleteRequest? delete,
        ChannelMutationTransaction transaction, CancellationToken ct)
    {
        await _privateMessages.Mutation.WaitAsync(ct);
        try
        {
            var entry = _privateMessages.Find(source.Id, clock.GetUtcNow())
                        ?? throw Error("MessageNotFound", "The temporary message expired.");
            var interaction = await database.BotInteractions.SingleAsync(x => x.Id == source.InteractionId, ct);
            if (!await IsStillAuthorizedAsync(interaction, installation, ct))
                throw Error("BotInteractionCancelled", "The interaction lost access.");
            var requestId = edit?.RequestId ?? delete!.RequestId;
            var operation = (edit is null ? "DeleteMessage:" : "EditMessage:") + source.Id.ToString("D");
            var hash = edit is not null
                ? Hash(JsonSerializer.Serialize(edit, Json))
                : Hash(JsonSerializer.Serialize(delete, Json));
            var prior = await ReadReceiptAsync<BotMessageDto>(installation.BotProfileId, requestId, operation, hash, ct,
                true);
            if (prior is not null)
            {
                await transaction.CommitAsync(ct);
                return prior;
            }

            _privateMessages.RequireReceiptCapacity(clock.GetUtcNow());
            var result = entry.Result;
            IReadOnlyList<BotResultAttachment> attachments = [];
            if (edit is not null)
            {
                BotContentValidation.Validate(edit.Message, Permissions(installation));
                result.Edit(edit.ExpectedVersion, JsonSerializer.Serialize(edit.Message, Json));
                attachments = await ValidateRichFilesAsync(installation, result.ChannelId, edit.Message, null, ct,
                    result.Id, interaction);
            }
            else
            {
                result.Delete(delete!.ExpectedVersion);
            }

            var next = entry with { Result = result, Attachments = attachments };
            var dto = PrivateDto(next);
            AddReceipt(installation.BotProfileId, requestId, operation, hash,
                dto with { Message = new BotMessageContentDto(), Attachments = null });
            await AppendEventAsync(interaction, installation, ct, true);
            await database.SaveChannelChangesAsync(ct);
            await transaction.CommitAsync(ct);
            _privateMessages.Put(result, attachments, entry.ExpiresAt);
            _privateMessages.PutReceipt(installation.BotProfileId, requestId, dto, entry.ExpiresAt);
            return dto;
        }
        finally
        {
            _privateMessages.Mutation.Release();
        }
    }
}
