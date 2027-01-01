using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Security;
using Rokat.Domain.Bots;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Bots;

/// <summary>Validates explicitly selected context and coordinates versioned progress and cooperative cancellation.</summary>
public sealed partial class EfBotInteractionService
{
    private async Task ValidateInvocationContextAsync(Guid channelId, BotInvocationContextDto? context,
        CancellationToken ct)
    {
        if (context is null) return;
        if (context.TargetMessageId == Guid.Empty || context.TargetUserId == Guid.Empty ||
            context.SelectedText is { Length: > 4000 } || context.Locale is { Length: > 64 } ||
            context.TimeZone is { Length: > 128 })
            throw Error("InvalidRequest", "The selected bot context is invalid.");
        if (context.Locale is { } locale)
            try
            {
                if (string.IsNullOrWhiteSpace(locale))
                    throw new CultureNotFoundException("The locale cannot be empty.");
                CultureInfo.GetCultureInfo(locale);
            }
            catch (CultureNotFoundException)
            {
                throw Error("InvalidRequest", "The selected locale is invalid.");
            }

        if (context.TimeZone is { } zone)
            try
            {
                TimeZoneInfo.FindSystemTimeZoneById(zone);
            }
            catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException
                                              or ArgumentException)
            {
                throw Error("InvalidRequest", "The selected time zone is invalid.");
            }

        if (context.TargetMessageId is { } messageId && !await database.Messages.AsNoTracking()
                .AnyAsync(x => x.Id == messageId && x.ChannelId == channelId && !x.IsDeleted, ct))
            throw Error("MessageNotFound", "The selected message is unavailable in this channel.");
        if (context.TargetUserId is { } target &&
            !await database.Users.AsNoTracking().AnyAsync(x => x.Id == target, ct))
            throw Error("ProfileNotFound", "The selected profile is unavailable.");
    }

    private BotPrivateMessageStore.Publication? SetInvocationContext(BotInteraction interaction,
        BotInvocationContextDto? context)
    {
        interaction.SetContext(
            context is null ? null : JsonSerializer.Serialize(context with { SelectedText = null }, Json),
            context?.SelectedText is not null, context?.AllowSelectedTextPublication ?? false);
        return context is null
            ? null
            : _privateMessages.ReserveContext(interaction.Id, context, interaction.ExpiresAt, clock.GetUtcNow());
    }

    private static BotInteractionDto DurableInteraction(BotInteractionDto dto)
    {
        return dto with
        {
            Content = null,
            Message = null,
            Messages = null,
            CallbackData = null,
            Values = null,
            Context = dto.Context is null ? null : dto.Context with { SelectedText = null },
            Progress = null,
            Form = null,
            Prompt = null,
            Notice = null,
            Input = null
        };
    }

    private async Task<BotInteractionDto> FailResponseAsync(BotPrincipal actor, Guid id,
        BotInteractionResponseRequest request, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.ErrorCode) ||
            request.ErrorCode.Length > 64 ||
            request.Content is not null || request.Message is not null ||
            request.Visibility is not (null or "Private" or "Public"))
            throw Error("InvalidRequest", "A failure response requires a stable error code and no message body.");
        await using var tx = await database.BeginChannelMutationAsync(ct);
        await access.RequireRuntimeAsync(actor, ct);
        var installation = await LockInstallationAsync(actor.InstallationId, ct);
        var interaction = await database.BotInteractions.SingleOrDefaultAsync(
                              x => x.Id == id && x.InstallationId == actor.InstallationId &&
                                   x.ExpiresAt > clock.GetUtcNow(), ct)
                          ?? throw Error("BotInteractionNotFound", "The operation was not found.");
        if (!await IsStillAuthorizedAsync(interaction, installation, ct))
            throw Error("BotInteractionCancelled", "The operation lost authorization.");
        var hash = Hash(JsonSerializer.Serialize(request, Json));
        var operation = $"FailResponse:{id:D}";
        var prior = await ReadReceiptAsync<BotInteractionDto>(actor.UserId, request.RequestId, operation, hash, ct);
        var changed = prior is null &&
                      interaction.Complete(request.RequestId, hash, null, request.ErrorCode, null, clock.GetUtcNow());
        var dto = changed
            ? await AppendEventAsync(interaction, installation, ct)
            : await ProjectAsync(interaction, installation, ct);
        if (changed) AddReceipt(actor.UserId, request.RequestId, operation, hash, DurableInteraction(dto));
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        return dto;
    }

    public async Task<BotInteractionDto> UpdateProgressAsync(BotPrincipal actor, Guid id,
        BotInteractionProgressRequest request, CancellationToken ct = default)
    {
        var progress = request.Progress;
        if (request.RequestId == Guid.Empty || progress is null || string.IsNullOrWhiteSpace(progress.Stage) ||
            progress.Stage.Length > 64 || progress.Description is { Length: > 400 } ||
            (progress.Percent is { } percent && (!double.IsFinite(percent) || percent is < 0 or > 100)) ||
            progress.Completed < 0 || progress.Total < 0 || progress.Completed > progress.Total)
            throw Error("InvalidRequest", "The progress values are invalid.");
        return await MutateLifecycleAsync(actor, null, id, request.RequestId, request.ExpectedVersion,
            "Progress", request, progress, ct);
    }

    public Task<BotInteractionDto> RequestCancellationAsync(SessionPrincipal actor, Guid id,
        BotInteractionCancelRequest request, CancellationToken ct = default)
    {
        return MutateLifecycleAsync(null, actor, id, request.RequestId, request.ExpectedVersion, "Cancel", request,
            null, ct);
    }

    public Task<BotInteractionDto> AcknowledgeCancellationAsync(BotPrincipal actor, Guid id,
        BotInteractionCancellationAckRequest request, CancellationToken ct = default)
    {
        return MutateLifecycleAsync(actor, null, id, request.RequestId, request.ExpectedVersion, "Cancellation",
            request, null, ct);
    }

    private async Task<BotInteractionDto> MutateLifecycleAsync(BotPrincipal? bot, SessionPrincipal? human,
        Guid id, Guid requestId, long expectedVersion, string operation, object request,
        BotInteractionProgressDto? progress, CancellationToken ct)
    {
        if (requestId == Guid.Empty || id == Guid.Empty || expectedVersion < 1)
            throw Error("InvalidRequest", "The operation identity and expected version are required.");
        await using var tx = await database.BeginChannelMutationAsync(ct);
        if (bot is not null) await access.RequireRuntimeAsync(bot, ct);
        if (human is not null)
        {
            RequireHuman(human);
            await SessionMutationAccess.RequireAsync(database, human, clock, ct);
        }

        var owner = await database.BotInteractions.AsNoTracking()
                        .Where(x => x.Id == id && x.ExpiresAt > clock.GetUtcNow())
                        .Select(x => new { x.InstallationId, x.UserId }).SingleOrDefaultAsync(ct)
                    ?? throw Error("BotInteractionNotFound", "The operation was not found.");
        if ((bot is not null && owner.InstallationId != bot.InstallationId) ||
            (human is not null && owner.UserId != human.UserId))
            throw Error("Forbidden", "This operation belongs to another actor.");
        var installation = await LockInstallationAsync(owner.InstallationId, ct);
        var interaction =
            await database.BotInteractions.SingleOrDefaultAsync(x => x.Id == id && x.ExpiresAt > clock.GetUtcNow(), ct)
            ?? throw Error("BotInteractionNotFound", "The operation was not found.");
        var tracked = database.Entry(interaction);
        if (tracked.State == EntityState.Unchanged) await tracked.ReloadAsync(ct);
        if (!await IsStillAuthorizedAsync(interaction, installation, ct))
            throw Error("BotInteractionCancelled", "The operation lost authorization.");
        var actorId = bot?.UserId ?? human!.UserId;
        var operationKey = operation + ":" + id.ToString("D");
        var hash = Hash(JsonSerializer.Serialize(request, Json));
        if (await ReadReceiptAsync<BotInteractionDto>(actorId, requestId, operationKey, hash, ct) is not null)
        {
            var replay = await ProjectAsync(interaction, installation, ct);
            await tx.CommitAsync(ct);
            return replay;
        }

        switch (operation)
        {
            case "Progress":
                interaction.ReportProgress(expectedVersion, clock.GetUtcNow());
                break;
            case "Cancel":
                interaction.RequestCancellation(expectedVersion, clock.GetUtcNow());
                break;
            default:
                interaction.AcknowledgeCancellation(expectedVersion, clock.GetUtcNow());
                break;
        }
        using var publication = progress is null
            ? null
            : _privateMessages.ReserveProgress(id, interaction.Version, progress, interaction.ExpiresAt, clock.GetUtcNow());
        var dto = await AppendEventAsync(interaction, installation, ct);
        AddReceipt(actorId, requestId, operationKey, hash, DurableInteraction(dto));
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        publication?.Publish();
        return dto;
    }
}
