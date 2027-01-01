using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Security;
using Rokat.Domain.Bots;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Moderation;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Bots;

/// <summary>Coordinates private native forms, callback notices and explicitly addressed dialogue continuations.</summary>
public sealed partial class EfBotInteractionService
{
    private static void RequirePrivateInputPublication(BotInteraction? interaction, bool publicResponse)
    {
        if (publicResponse && interaction is { HasPrivateInput: true, AllowInputPublication: false })
            throw Error("BotInputPublicationDenied",
                "Publishing an answer derived from private bot input requires explicit consent.");
    }

    public async Task<BotInteractionDto> PresentAsync(BotPrincipal actor, Guid id,
        BotInteractionPresentationRequest request, CancellationToken ct = default)
    {
        if (request.RequestId == Guid.Empty || request.ExpectedVersion < 1 ||
            (request.Form is null ? 0 : 1) + (request.Prompt is null ? 0 : 1) + (request.Notice is null ? 0 : 1) != 1)
            throw BotNativeInputValidation.Invalid();
        BotNativeInputValidation.RequireEnvelope(request);
        if (request.Form is { } form) BotNativeInputValidation.ValidateForm(form);
        if (request.Prompt is { } prompt && (string.IsNullOrWhiteSpace(prompt.Text) || prompt.Text.Length > 4000 ||
                                             prompt.Placeholder?.Length > 300 || prompt.CallbackData?.Length > 128) ||
            request.Notice is { } notice && (string.IsNullOrWhiteSpace(notice.Text) || notice.Text.Length > 300 ||
                                             notice.Style is not ("info" or "success" or "warning" or "error")))
            throw BotNativeInputValidation.Invalid();
        await using var tx = await database.BeginChannelMutationAsync(ct);
        await access.RequireRuntimeAsync(actor, ct);
        var installation = await LockInstallationAsync(actor.InstallationId, ct);
        var interaction = await database.BotInteractions.SingleOrDefaultAsync(
                              x => x.Id == id && x.InstallationId == installation.Id && x.ExpiresAt > clock.GetUtcNow(),
                              ct)
                          ?? throw Error("BotInteractionNotFound", "The addressed operation was not found.");
        if (!await IsStillAuthorizedAsync(interaction, installation, ct))
            throw Error("BotInteractionCancelled", "The operation lost authorization.");
        var hash = Hash(JsonSerializer.Serialize(request, Json));
        var operation = "Presentation:" + id.ToString("D");
        if (await ReadReceiptAsync<BotInteractionDto>(actor.UserId, request.RequestId, operation, hash, ct) is not null)
        {
            var replay = await ProjectAsync(interaction, installation, ct);
            await tx.CommitAsync(ct);
            return replay;
        }

        if (interaction.Version != request.ExpectedVersion) throw Error("Conflict", "The operation changed.");
        // A restored repeat keeps its original result. For a new presentation the response deadline
        // takes precedence over the stored state, including after the worker has marked it Expired.
        interaction.RequireResponseTime(clock.GetUtcNow());
        if (interaction.State is not (BotInteractionState.Pending or BotInteractionState.Completed))
            throw Error("BotInteractionNotPending",
                "The operation cannot show a new presentation in its current state.");
        if (request.Notice is not null)
            interaction.RecordMessage("Notice", null, clock.GetUtcNow());
        else interaction.RequestInput(request.ExpectedVersion, clock.GetUtcNow());
        var presentation = request.Notice is { } body
            ? request with { Notice = body with { Id = request.RequestId } }
            : request;
        using var publication = _privateMessages.ReservePresentation(id, interaction.Version, presentation,
            interaction.ExpiresAt, clock.GetUtcNow());
        var dto = await AppendEventAsync(interaction, installation, ct);
        AddReceipt(actor.UserId, request.RequestId, operation, hash, DurableInteraction(dto));
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        publication.Publish();
        return dto;
    }

    public async Task<BotInteractionDto> SubmitInputAsync(SessionPrincipal actor, Guid id,
        BotInteractionSubmitRequest request, CancellationToken ct = default)
    {
        RequireHuman(actor);
        if (request.RequestId == Guid.Empty || request.ExpectedVersion < 1 ||
            request.AttachmentIds is { Count: > 10 } || request.AttachmentIds?.Any(x => x == Guid.Empty) == true ||
            request.AttachmentIds?.Distinct().Count() != request.AttachmentIds?.Count)
            throw BotNativeInputValidation.Invalid();
        BotNativeInputValidation.RequireEnvelope(request);
        using var fileLease = request.AttachmentIds is { Count: > 0 }
            ? await Application.Files.FileReferenceGate.EnterAsync(ct)
            : null;
        await using var tx = await database.BeginChannelMutationAsync(ct);
        await SessionMutationAccess.RequireAsync(database, actor, clock, ct);
        var owner = await database.BotInteractions.AsNoTracking()
            .Where(x => x.Id == id && x.UserId == actor.UserId && x.ExpiresAt > clock.GetUtcNow())
            .Select(x => new { x.InstallationId }).SingleOrDefaultAsync(ct) ?? throw Error("BotInteractionNotFound",
            "The addressed operation was not found.");
        var installation = await LockInstallationAsync(owner.InstallationId, ct);
        var parent = await database.BotInteractions.SingleAsync(x => x.Id == id, ct);
        var tracked = database.Entry(parent);
        if (tracked.State == EntityState.Unchanged) await tracked.ReloadAsync(ct);
        if (!await IsStillAuthorizedAsync(parent, installation, ct))
            throw Error("BotInteractionCancelled", "The operation lost authorization.");
        var hash = Hash(JsonSerializer.Serialize(request, Json));
        var prior = await database.BotInteractions.SingleOrDefaultAsync(
            x => x.UserId == actor.UserId && x.RequestId == request.RequestId, ct);
        if (prior is not null)
        {
            if (prior.RequestHash != hash || prior.OriginInteractionId != id)
                throw Error("Conflict", "RequestId was used for another reply.");
            var replay = await ProjectAsync(prior, installation, ct);
            await tx.CommitAsync(ct);
            return replay;
        }

        if (parent.State != BotInteractionState.WaitingForInput || parent.Version != request.ExpectedVersion)
            throw Error("BotInteractionNotWaiting", "The operation is no longer waiting at this version.");
        var presentation = _privateMessages.Presentation(id, parent.Version, clock.GetUtcNow())
                           ?? throw Error("BotInteractionCancelled", "The temporary form or reply prompt was lost.");
        BotInteractionInputDto input;
        if (presentation.Form is { } form)
        {
            if (request.Text is not null) throw BotNativeInputValidation.Invalid();
            input = await FormInputAsync(actor.UserId, installation, parent.ChannelId, form, request.Values,
                request.AttachmentIds, ct);
        }
        else if (presentation.Prompt is { } prompt)
        {
            if (request.Values is { Count: > 0 } ||
                (!prompt.AllowAttachments && request.AttachmentIds is { Count: > 0 }))
                throw BotNativeInputValidation.Invalid();
            input = new BotInteractionInputDto(Text: request.Text, AttachmentIds: request.AttachmentIds?.ToArray(),
                CallbackData: prompt.CallbackData);
        }
        else
        {
            throw Error("BotInteractionNotWaiting", "The operation does not accept input.");
        }

        if (!await IsOnlineAsync(installation, ct)) throw Error("BotUnavailable", "The bot is offline.");
        await RequireInteractionQueueAsync(installation.Id, ct, parent.Id);
        await MemberTimeoutAccess.RequireAsync(database, actor.UserId, clock, ct);
        var user = await database.Users.AsNoTracking().SingleAsync(x => x.Id == actor.UserId, ct);
        var child = new BotInteraction(Guid.NewGuid(), request.RequestId, hash, installation.Id, parent.ChannelId,
            actor.UserId,
            user.DisplayName, parent.CommandKey, parent.CommandJson, parent.CommandSignature,
            JsonSerializer.Serialize(""), parent.IsPublic,
            clock.GetUtcNow(), presentation.Form is not null ? "FormSubmit" : "Reply", sourceId: parent.SourceId,
            allowSelectedFilePublication: request.AllowSelectedFilePublication);
        child.ContinueFrom(parent.Id, parent.OperationId, parent.ExpiresAt, parent.RequiresCommandValidation);
        child.SetPrivateInput(true, request.AllowInputPublication);
        var inherited = _privateMessages.Context(parent.Id, clock.GetUtcNow()) ??
                        (parent.ContextJson is { } json
                            ? JsonSerializer.Deserialize<BotInvocationContextDto>(json, Json)
                            : null);
        using var contextPublication = SetInvocationContext(child, inherited);
        using var inputPublication = _privateMessages.ReserveInput(child.Id, input, child.ExpiresAt, clock.GetUtcNow());
        parent.AcceptInput(request.ExpectedVersion, clock.GetUtcNow());
        database.BotInteractions.Add(child);
        if (request.AttachmentIds is { Count: > 0 })
            await BotResourceAccess.GrantSelectedFilesAsync(database, installation, child, request.AttachmentIds, ct);
        await AppendEventAsync(parent, installation, ct);
        var dto = await AppendEventAsync(child, installation, ct);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        contextPublication?.Publish();
        inputPublication.Publish();
        return dto;
    }

    private async Task<BotInteractionInputDto?> CommandInputAsync(Guid userId, BotInstallation installation,
        Guid channelId,
        BotCommandDefinitionDto command, IReadOnlyDictionary<string, JsonElement>? values,
        IReadOnlyList<Guid>? attachments,
        CancellationToken ct)
    {
        BotNativeInputValidation.ValidateCommand(command);
        if (values is { Count: > 25 } ||
            values?.Keys.Any(key => (command.Parameters ?? []).All(x => x.Name != key)) == true)
            throw BotNativeInputValidation.Invalid();
        if (values is not null) BotNativeInputValidation.RequireEnvelope(values);
        var canonical = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var resolved = new Dictionary<string, IReadOnlyList<BotSelectionOptionDto>>(StringComparer.Ordinal);
        foreach (var parameter in command.Parameters ?? [])
        {
            if (values is null || !values.TryGetValue(parameter.Name, out var value) ||
                value.ValueKind == JsonValueKind.Undefined) continue;
            canonical[parameter.Name] = value.Clone();
            var collection = BotNativeInputValidation.IsResource(parameter.Type) || parameter.Type == "attachment"
                ? ResourceItems(value, parameter.MaxValues > 1)
                : [];
            if (BotNativeInputValidation.IsResource(parameter.Type))
                resolved[parameter.Name] = await ResolveSelectionsAsync(userId, installation, channelId, parameter.Type,
                    collection, parameter.SelectionFilter, ct);
            if (parameter.Type == "attachment") RequireSelectedAttachments(collection, attachments);
        }

        if (canonical.Count == 0 && resolved.Count == 0) return null;
        return new BotInteractionInputDto(canonical, AttachmentIds: attachments?.ToArray(), ResolvedValues: resolved);
    }

    private async Task<BotInteractionInputDto> FormInputAsync(Guid userId, BotInstallation installation, Guid channelId,
        BotFormDto form, IReadOnlyDictionary<string, JsonElement>? values, IReadOnlyList<Guid>? attachments,
        CancellationToken ct)
    {
        if (values is { Count: > 10 } || values?.Keys.Any(key => form.Fields.All(x => x.Key != key)) == true)
            throw BotNativeInputValidation.Invalid();
        var canonical = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var resolved = new Dictionary<string, IReadOnlyList<BotSelectionOptionDto>>(StringComparer.Ordinal);
        var declaredAttachments = new HashSet<Guid>();
        foreach (var field in form.Fields)
        {
            if (values is null || !values.TryGetValue(field.Key, out var value)) continue;
            canonical[field.Key] = value.Clone();
            if (value.ValueKind == JsonValueKind.Null) continue;
            if (BotNativeInputValidation.IsResource(field.Type))
                resolved[field.Key] = await ResolveSelectionsAsync(userId, installation, channelId, field.Type,
                    ResourceItems(value, true), field.SelectionFilter, ct);
            if (field.Type != "attachment") continue;

            RequireSelectedAttachments(ResourceItems(value, true), attachments);
            foreach (var item in ResourceItems(value, true))
                declaredAttachments.Add(BotNativeInputValidation.GuidValue(item));
        }

        if ((attachments ?? []).Any(id => !declaredAttachments.Contains(id))) throw BotNativeInputValidation.Invalid();
        return new BotInteractionInputDto(canonical, AttachmentIds: attachments?.ToArray(), ResolvedValues: resolved,
            CallbackData: form.CallbackData);
    }

    // Resource identities still need a bounded transport shape before authorization can run.
    private static JsonElement[] ResourceItems(JsonElement value, bool collection)
    {
        if (!collection) return [value];
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 25)
            throw BotNativeInputValidation.Invalid();
        return [.. value.EnumerateArray()];
    }

    private static void RequireSelectedAttachments(IEnumerable<JsonElement> values, IReadOnlyList<Guid>? attachments)
    {
        if (values.Any(value => !(attachments ?? []).Contains(BotNativeInputValidation.GuidValue(value))))
            throw BotNativeInputValidation.Invalid();
    }
}
