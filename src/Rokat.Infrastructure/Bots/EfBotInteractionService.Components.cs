using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Security;
using Rokat.Domain.Bots;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Moderation;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Bots;

/// <summary>Delivers source-owned callback data and validated simple selections without declared action schemas.</summary>
public sealed partial class EfBotInteractionService
{
    public async Task<BotInteractionDto> InvokeComponentAsync(SessionPrincipal actor, BotComponentInvokeRequest request,
        CancellationToken ct = default)
    {
        RequireHuman(actor);
        if (request.RequestId == Guid.Empty || request.SourceId == Guid.Empty || request.InstallationId == Guid.Empty ||
            string.IsNullOrEmpty(request.ComponentKey) || request.SourceVersion < 1 ||
            request.Values is { Count: > 25 }) throw Error("InvalidRequest", "The callback request is invalid.");
        await using var tx = await database.BeginChannelMutationAsync(ct);
        await SessionMutationAccess.RequireAsync(database, actor, clock, ct);
        var installation = await LockInstallationAsync(request.InstallationId, ct);
        var source = _privateMessages.Find(request.SourceId, clock.GetUtcNow())?.Result ??
                     await database.BotInteractionResults.SingleOrDefaultAsync(
                         x => x.Id == request.SourceId && x.InstallationId == installation.Id, ct)
                     ?? throw Error("BotComponentUnavailable", "The source message was not found.");
        if (source.InstallationId != installation.Id)
            throw Error("BotComponentUnavailable", "The control belongs to another installation.");
        if (!source.IsPublic && source.UserId != actor.UserId)
            throw Error("Forbidden", "The private message belongs to another profile.");
        await RequireHumanChannelAsync(actor.UserId, source.ChannelId, ct);
        await RequireInstallationChannelAsync(installation, source.ChannelId, Permissions(installation),
            source.IsPublic, ct);
        var hash = Hash(JsonSerializer.Serialize(request, Json));
        var prior = await database.BotInteractions.SingleOrDefaultAsync(
            x => x.UserId == actor.UserId && x.RequestId == request.RequestId, ct);
        if (prior is not null)
        {
            if (prior.RequestHash != hash) throw Error("Conflict", "RequestId was used for another callback.");
            var replay = await ProjectAsync(prior, installation, ct);
            await tx.CommitAsync(ct);
            return replay;
        }

        if (source.Deleted || (!source.IsPublic &&
                               !await database.BotInteractions.AnyAsync(
                                   x => x.Id == source.InteractionId && x.ExpiresAt > clock.GetUtcNow(), ct)))
            throw Error("BotComponentUnavailable", "The source message is no longer available.");
        if (source.PublicMessageId is { } messageId &&
            !await database.Messages.AnyAsync(x => x.Id == messageId && !x.IsDeleted, ct))
            throw Error("BotComponentUnavailable", "The source message was deleted.");
        if (request.SourceVersion != source.Version)
            throw Error("BotSourceVersionConflict",
                "The source message changed; refresh it before using this control.");
        var content = JsonSerializer.Deserialize<BotMessageContentDto>(source.MessageJson, Json)!;
        if (content.ExpiresAt <= clock.GetUtcNow()) throw Error("BotComponentExpired", "The message controls expired.");
        var component = (content.Components ?? []).SelectMany(x => x.Components)
                        .SingleOrDefault(x => x.ComponentKey == request.ComponentKey)
                        ?? throw Error("BotComponentUnavailable", "The control no longer exists.");
        if (component.ExpiresAt <= clock.GetUtcNow()) throw Error("BotComponentExpired", "The control expired.");
        if (component.Disabled || component.Style == "link" || string.IsNullOrEmpty(component.CallbackData))
            throw Error("BotComponentUnavailable", "The control is unavailable.");
        var values = request.Values ?? [];
        IReadOnlyList<BotSelectionOptionDto>? resolved = null;
        switch (component.Type)
        {
            case "button" when values.Count != 0:
            case "select" when values.Count < component.MinValues || values.Count > component.MaxValues ||
                               values.Distinct().Count() != values.Count ||
                               values.Any(v => (component.Options ?? []).All(x => x.Value != v)):
                throw Error("InvalidRequest", "The selection is invalid.");
        }
        if (component.Type is "user_select" or "role_select" or "channel_select")
        {
            if (values.Count < component.MinValues || values.Count > component.MaxValues)
                throw BotNativeInputValidation.Invalid();
            resolved = await ResolveSelectionsAsync(actor.UserId, installation, source.ChannelId, component.Type[..^7],
                values.Select(x => JsonSerializer.SerializeToElement(x)), component.SelectionFilter, ct);
        }

        if (!await IsOnlineAsync(installation, ct)) throw Error("BotUnavailable", "The bot is offline.");
        await RequireInteractionQueueAsync(installation.Id, ct);
        await MemberTimeoutAccess.RequireAsync(database, actor.UserId, clock, ct);
        var user = await database.Users.AsNoTracking().SingleAsync(x => x.Id == actor.UserId, ct);
        var command = new BotCommandDefinitionDto("callback", "Message callback");
        await ValidateInvocationContextAsync(source.ChannelId, request.Context, ct);
        var interaction = new BotInteraction(Guid.NewGuid(), request.RequestId, hash, installation.Id, source.ChannelId,
            actor.UserId, user.DisplayName, command.Key, JsonSerializer.Serialize(command, Json), Signature(command),
            JsonSerializer.Serialize(""), source.IsPublic, clock.GetUtcNow(), "Callback",
            source.IsPublic && resolved is null ? component.CallbackData : null,
            source.IsPublic && resolved is null ? JsonSerializer.Serialize(values, Json) : null, source.Id);
        if (content.ExpiresAt is { } sourceDeadline) interaction.LimitLifetime(sourceDeadline);
        if (component.ExpiresAt is { } componentDeadline) interaction.LimitLifetime(componentDeadline);
        if (!source.IsPublic)
            interaction.LimitLifetime(await database.BotInteractions.Where(x => x.Id == source.InteractionId)
                .Select(x => x.ExpiresAt).SingleAsync(ct));
        using var contextPublication = SetInvocationContext(interaction, request.Context);
        interaction.SetSourceContext(request.ComponentKey, source.Version, source.PublicMessageId,
            source.InteractionId == Guid.Empty ? null : source.InteractionId, source.OperationId);
        using var callbackPublication = !source.IsPublic || resolved is not null
            ? _privateMessages.ReserveCallback(interaction.Id, component.CallbackData!, values, interaction.ExpiresAt,
                clock.GetUtcNow())
            : null;
        interaction.SetPrivateInput(resolved is not null, false);
        using var inputPublication = resolved is null
            ? null
            : _privateMessages.ReserveInput(interaction.Id,
                new BotInteractionInputDto(ResolvedValues: new Dictionary<string, IReadOnlyList<BotSelectionOptionDto>>
                { [request.ComponentKey] = resolved }), interaction.ExpiresAt, clock.GetUtcNow());
        database.BotInteractions.Add(interaction);
        var result = await AppendEventAsync(interaction, installation, ct);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        contextPublication?.Publish();
        inputPublication?.Publish();
        callbackPublication?.Publish();
        return result with { Context = request.Context };
    }
}
