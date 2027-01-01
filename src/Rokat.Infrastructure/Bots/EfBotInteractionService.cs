using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Channels;
using Rokat.Application.Security;
using Rokat.Domain.Bots;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Moderation;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;
using Permission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Infrastructure.Bots;

/// <summary>Commits addressed bot commands, private recovery events and optional public responses together.</summary>
public sealed partial class EfBotInteractionService(
    RokatDbContext database,
    IBotAccessStore access,
    IChannelAuthorizationStore authorization,
    IBotOnlinePresence presence,
    TimeProvider clock,
    BotPrivateMessageStore? privateMessages = null,
    BotMaintenanceSchedule? maintenance = null) : IBotInteractionService
{
    private readonly BotPrivateMessageStore _privateMessages = privateMessages ?? BotPrivateMessageStore.Shared;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static TextChannelException Error(string code, string message)
    {
        return new TextChannelException(code, message);
    }

    private static BotManifestDto Manifest(BotInstallation installation)
    {
        return JsonSerializer.Deserialize<BotManifestDto>(installation.ManifestJson, Json)
               ?? throw Error("BotConfigurationInvalid", "The approved bot configuration is invalid.");
    }

    private static string[] Permissions(BotInstallation installation)
    {
        return JsonSerializer.Deserialize<string[]>(installation.PermissionsJson, Json) ?? [];
    }

    private static string Hash(string value)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private static string Signature(BotCommandDefinitionDto command)
    {
        return Hash(JsonSerializer.Serialize(new { command.Key, command.Parameters }, Json));
    }

    public async Task<IReadOnlyList<BotCommandCatalogEntryDto>> GetCommandsAsync(SessionPrincipal actor, Guid channelId,
        CancellationToken ct = default)
    {
        RequireHuman(actor);
        await RequireHumanChannelAsync(actor.UserId, channelId, ct);
        var entries = new List<BotCommandCatalogEntryDto>();
        foreach (var installation in await database.BotInstallations.AsNoTracking()
                     .Where(x => x.State == BotInstallationState.Active).ToArrayAsync(ct))
        {
            if (!await BotResourceAccess.ChannelAllowedAsync(database, installation, channelId, ct)) continue;
            var user = await database.Users.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == installation.BotProfileId, ct);
            if (user is null) continue;
            var commands = Manifest(installation).Commands;
            if (commands.Count == 0) continue;
            var online = await IsOnlineAsync(installation, ct);
            var canPublish = Permissions(installation).Contains(BotPermissions.MessagesSend);
            entries.AddRange(commands.Select(command => new BotCommandCatalogEntryDto(installation.Id, user.Id, user.DisplayName,
                    installation.CommandNamespace, command, online, canPublish)));
        }

        return (BotCommandCatalogEntryDto[])[.. entries.OrderBy(x => x.CommandNamespace, StringComparer.Ordinal)
            .ThenBy(x => x.Command.Key, StringComparer.Ordinal)];
    }

    public async Task<BotInteractionDto> InvokeAsync(SessionPrincipal actor, BotInteractionRequest request,
        CancellationToken ct = default)
    {
        RequireHuman(actor);
        if (request.RequestId == Guid.Empty || request.InstallationId == Guid.Empty ||
            request.ChannelId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.CommandKey) || request.Arguments is null or { Length: > 4000 } ||
            request.Visibility is not ("Private" or "Public") || request.AttachmentIds is { Count: > 10 } ||
            request.AttachmentIds?.Any(x => x == Guid.Empty) == true ||
            request.AttachmentIds?.Distinct().Count() != request.AttachmentIds?.Count)
            throw Error("InvalidRequest", "The command request is invalid.");
        var hash = Hash(JsonSerializer.Serialize(request, Json));
        using var fileLease = request.AttachmentIds is { Count: > 0 }
            ? await Application.Files.FileReferenceGate.EnterAsync(ct)
            : null;
        await using var tx = await database.BeginChannelMutationAsync(ct);
        await SessionMutationAccess.RequireAsync(database, actor, clock, ct);
        var installation = await LockInstallationAsync(request.InstallationId, ct);
        await RequireHumanChannelAsync(actor.UserId, request.ChannelId, ct);
        await RequireInstallationChannelAsync(installation, request.ChannelId, Permissions(installation),
            request.Visibility == "Public", ct);
        var prior = await database.BotInteractions.SingleOrDefaultAsync(
            x => x.UserId == actor.UserId && x.RequestId == request.RequestId, ct);
        if (prior is not null)
        {
            if (prior.RequestHash != hash) throw Error("Conflict", "RequestId was used for another command.");
            var receipt = await ProjectAsync(prior, installation, ct);
            await tx.CommitAsync(ct);
            return receipt;
        }

        var command = Manifest(installation).Commands.SingleOrDefault(x => x.Key == request.CommandKey)
                      ?? throw Error("BotCommandNotFound", "The bot command is unavailable.");
        if (command.Parameters is { Count: > 0 } && !string.IsNullOrEmpty(request.Arguments))
            throw BotNativeInputValidation.Invalid();
        if (!await IsOnlineAsync(installation, ct)) throw Error("BotUnavailable", "The bot is offline.");
        await RequireInteractionQueueAsync(installation.Id, ct);
        await MemberTimeoutAccess.RequireAsync(database, actor.UserId, clock, ct);
        var user = await database.Users.AsNoTracking().SingleAsync(x => x.Id == actor.UserId, ct);
        var context = request.Context;
        await ValidateInvocationContextAsync(request.ChannelId, context, ct);
        var input = await CommandInputAsync(actor.UserId, installation, request.ChannelId, command, request.Parameters,
            request.AttachmentIds, ct);
        var interaction = new BotInteraction(Guid.NewGuid(), request.RequestId, hash, installation.Id,
            request.ChannelId,
            actor.UserId, user.DisplayName, command.Key, JsonSerializer.Serialize(command, Json), Signature(command),
            JsonSerializer.Serialize(request.Arguments, Json), request.Visibility == "Public", clock.GetUtcNow(),
            allowSelectedFilePublication: request.AllowSelectedFilePublication);
        using var contextPublication = SetInvocationContext(interaction, context);
        interaction.SetPrivateInput(input is not null, request.AllowInputPublication);
        using var inputPublication = input is null
            ? null
            : _privateMessages.ReserveInput(interaction.Id, input, interaction.ExpiresAt, clock.GetUtcNow());
        database.BotInteractions.Add(interaction);
        if (request.AttachmentIds is { Count: > 0 })
            await BotResourceAccess.GrantSelectedFilesAsync(database, installation, interaction, request.AttachmentIds,
                ct);
        var result = await AppendEventAsync(interaction, installation, ct);
        await database.SaveChannelChangesAsync(ct);
        await tx.CommitAsync(ct);
        contextPublication?.Publish();
        inputPublication?.Publish();
        return result with { Context = context, Input = input };
    }

    public async Task<BotInteractionDto> GetForUserAsync(SessionPrincipal actor, Guid id,
        CancellationToken ct = default)
    {
        RequireHuman(actor);
        var interaction = await database.BotInteractions.AsNoTracking()
                              .SingleOrDefaultAsync(
                                  x => x.Id == id && x.UserId == actor.UserId && x.ExpiresAt > clock.GetUtcNow(), ct)
                          ?? throw Error("BotInteractionNotFound", "The command was not found.");
        await RequireHumanChannelAsync(actor.UserId, interaction.ChannelId, ct, false);
        var installation = await database.BotInstallations.AsNoTracking()
            .SingleAsync(x => x.Id == interaction.InstallationId, ct);
        if (!await IsStillAuthorizedAsync(interaction, installation, ct))
            throw Error("BotInteractionCancelled", "The interaction lost access.");
        return await ProjectAsync(interaction, installation, ct);
    }

    public async Task<BotInteractionDto> GetForBotAsync(BotPrincipal actor, Guid id, CancellationToken ct = default)
    {
        var current = await access.RequireRuntimeAsync(actor, ct);
        var interaction = await database.BotInteractions.AsNoTracking().SingleOrDefaultAsync(
                              x => x.Id == id && x.InstallationId == actor.InstallationId &&
                                   x.ExpiresAt > clock.GetUtcNow(), ct)
                          ?? throw Error("BotInteractionNotFound", "The command was not found.");
        await RequireCurrentScopeAsync(current, interaction.ChannelId, ct);
        var installation = await database.BotInstallations.AsNoTracking()
            .SingleAsync(x => x.Id == actor.InstallationId, ct);
        if (!await IsStillAuthorizedAsync(interaction, installation, ct))
            throw Error("BotInteractionCancelled", "The interaction lost access.");
        return await ProjectAsync(interaction, installation, ct);
    }

    public async Task<BotInteractionDto> RespondAsync(BotPrincipal actor, Guid id,
        BotInteractionResponseRequest request, CancellationToken ct = default)
    {
        if (request.ErrorCode is not null) return await FailResponseAsync(actor, id, request, ct);
        var interaction = await GetForBotAsync(actor, id, ct);
        await SendMessageCoreAsync(actor, interaction.ChannelId, new BotMessageSendRequest(request.RequestId,
            request.Message ?? new BotMessageContentDto(request.Content ?? request.ErrorCode), InteractionId: id,
            Visibility: request.Visibility), initialResponse: true, ct);
        return await GetForBotAsync(actor, id, ct);
    }

    public async Task<BotInteractionSnapshotDto> GetSnapshotAsync(BotPrincipal actor, CancellationToken ct = default)
    {
        var current = await access.RequireCurrentAsync(actor, ct);
        await using var snapshot = await database.BeginReadSnapshotAsync(ct);
        var installation = await database.BotInstallations.AsNoTracking()
            .SingleAsync(x => x.Id == actor.InstallationId, ct);
        current = ReadContext(actor, installation, current);
        var sequence = await database.BotInteractionStreams.AsNoTracking()
            .Where(x => x.InstallationId == actor.InstallationId)
            .Select(x => x.Sequence).SingleOrDefaultAsync(ct);
        var pending = await database.BotInteractions.AsNoTracking().Where(x =>
            x.InstallationId == actor.InstallationId &&
            (x.State == BotInteractionState.Pending || x.State == BotInteractionState.CancellationRequested ||
             x.State == BotInteractionState.WaitingForInput)).ToArrayAsync(ct);
        var rows = new List<BotInteractionDto>();
        foreach (var interaction in pending)
            if (await CanReceiveAsync(current, interaction.ChannelId, ct) &&
                interaction.ExpiresAt > clock.GetUtcNow() &&
                await IsStillAuthorizedAsync(interaction, installation, ct))
                rows.Add(await ProjectAsync(interaction, installation, ct));
        await snapshot.CommitAsync(ct);
        return new BotInteractionSnapshotDto(rows, sequence);
    }

    public async Task<BotInteractionReplayDto> GetEventsAsync(BotPrincipal actor, long after, int limit,
        CancellationToken ct = default)
    {
        if (after < 0 || limit < 1 || limit > 100)
            throw Error("InvalidRequest", "The replay cursor or limit is invalid.");
        var current = await access.RequireRuntimeAsync(actor, ct);
        await using var snapshot = await database.BeginReadSnapshotAsync(ct);
        var installation = await database.BotInstallations.AsNoTracking()
            .SingleAsync(x => x.Id == actor.InstallationId, ct);
        current = ReadContext(actor, installation, current);
        var sequence = await database.BotInteractionStreams.AsNoTracking()
            .Where(x => x.InstallationId == actor.InstallationId)
            .Select(x => x.Sequence).SingleOrDefaultAsync(ct);
        if (after > sequence) throw Error("SnapshotRequired", "The stream cursor requires a new snapshot.");
        var retained = await database.BotInteractionEvents.AsNoTracking().Where(x =>
                x.InstallationId == actor.InstallationId &&
                x.ExpiresAt > clock.GetUtcNow()).OrderBy(x => x.Sequence).Select(x => (long?)x.Sequence)
            .FirstOrDefaultAsync(ct);
        if (after < sequence && (retained is null || after < retained - 1))
            throw Error("SnapshotRequired", "The stream cursor has expired; obtain a new snapshot.");
        var batch = await database.BotInteractionEvents.AsNoTracking().Where(x =>
            x.InstallationId == actor.InstallationId &&
            x.Sequence > after &&
            x.ExpiresAt > clock.GetUtcNow()).OrderBy(x => x.Sequence).Take(limit).ToArrayAsync(ct);
        var events = new List<BotInteractionEventDto>();
        foreach (var row in batch)
        {
            if (!await CanReceiveAsync(current, row.ChannelId, ct)) continue;
            var botPermissions = await authorization.GetEffectiveAsync(actor.UserId, row.ChannelId, ct);
            if (!botPermissions.Has(Permission.ViewChannel)) continue;
            var payload = JsonSerializer.Deserialize<BotInteractionDto>(row.Payload, Json);
            if (payload is null) continue;
            var liveAccess = await database.BotInteractions.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == row.InteractionId && x.ExpiresAt > clock.GetUtcNow(), ct);
            if (liveAccess is null || !await IsStillAuthorizedAsync(liveAccess, installation, ct)) continue;
            if (payload.State == "Pending")
                // The interaction and its permissions belong to the same read snapshot; time can still advance.
                if (!liveAccess.IsPending || clock.GetUtcNow() >= liveAccess.ExpiresAt)
                    continue;

            payload = await ProjectAsync(liveAccess, installation, ct);
            events.Add(new BotInteractionEventDto(row.EventId, row.InstallationId, row.Sequence,
                "BotInteractionChanged", payload));
        }

        var next = batch.Length == 0 ? sequence : batch[^1].Sequence;
        await snapshot.CommitAsync(ct);
        return new BotInteractionReplayDto(events, next < sequence, next, sequence);
    }

    public async Task ExpirePendingAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var responseCutoff = now - BotInteraction.MaximumResponseTime;
        var pending = database.BotInteractions.AsNoTracking().Where(x =>
            x.State == BotInteractionState.Pending || x.State == BotInteractionState.CancellationRequested ||
            x.State == BotInteractionState.WaitingForInput);
        var ids = await pending.Where(x => x.ExpiresAt <= now ||
                (x.State != BotInteractionState.WaitingForInput && x.CreatedAt <= responseCutoff))
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Select(x => x.Id).Take(200).ToListAsync(ct);

        // Only due or apparently invalid rows need a write transaction. Recheck after acquiring it.
        if (maintenance is null || maintenance.NextAccessCheck <= now)
        {
            var live = pending.Where(x => x.ExpiresAt > now &&
                (x.State == BotInteractionState.WaitingForInput || x.CreatedAt > responseCutoff));
            if (maintenance?.After is { } after) live = live.Where(x => x.Id.CompareTo(after) > 0);
            var page = await live.OrderBy(x => x.Id).Take(200).ToArrayAsync(ct);
            if (page.Length > 0)
            {
                var installations = page.Select(x => x.InstallationId).Distinct().ToArray();
                var parents = await database.BotInstallations.AsNoTracking()
                    .Where(x => installations.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
                HashSet<(Guid, Guid, Guid, bool)> allowed = [];
                foreach (var row in page)
                    if (parents.TryGetValue(row.InstallationId, out var parent) &&
                        !await IsStillAuthorizedAsync(row, parent, ct, allowed))
                        ids.Add(row.Id);
            }

            if (maintenance is not null)
            {
                maintenance.After = page.Length == 200 ? page[^1].Id : null;
                maintenance.NextAccessCheck = maintenance.After.HasValue ? now : now.AddSeconds(5);
            }
        }

        foreach (var id in ids)
        {
            await using var transaction = await database.BeginChannelMutationAsync(ct,
                database.Database.IsSqlite() ? null : IsolationLevel.ReadCommitted);
            var interaction = await database.BotInteractions.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (interaction is null || !interaction.IsPending)
            {
                await transaction.CommitAsync(ct);
                continue;
            }

            var installation = await LockInstallationAsync(interaction.InstallationId, ct, false);
            var changed = interaction.Expire(now);
            if (!changed && !await IsStillAuthorizedAsync(interaction, installation, ct))
                changed = interaction.Cancel();
            if (changed) await AppendEventAsync(interaction, installation, ct);
            await database.SaveChannelChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        if (maintenance is not null && maintenance.NextCleanup > now) return;
        _privateMessages.Purge(now);
        await database.BotInteractionEvents.Where(x => x.ExpiresAt <= now).ExecuteDeleteAsync(ct);
        var retiredPublic = database.BotInteractionResults.Where(x => x.IsPublic && x.PublicMessageId != null &&
                                                                      !database.Messages.Any(m =>
                                                                          m.Id == x.PublicMessageId && !m.IsDeleted))
            .Select(x => x.Id);
        await database.BotResultAttachments.Where(x => retiredPublic.Contains(x.ResultId)).ExecuteDeleteAsync(ct);
        await database.BotInteractionResults.Where(x => retiredPublic.Contains(x.Id)).ExecuteDeleteAsync(ct);
        await PublicBotAttachmentReferences.RepairDetachedAsync(database, ct);
        var expired = database.BotInteractions.Where(x => x.ExpiresAt <= now).Select(x => x.Id);
        var resultIds = database.BotInteractionResults.Where(x => expired.Contains(x.InteractionId) && !x.IsPublic)
            .Select(x => x.Id);
        await database.BotResultAttachments.Where(x => resultIds.Contains(x.ResultId)).ExecuteDeleteAsync(ct);
        await database.BotInteractionResults.Where(x => expired.Contains(x.InteractionId) && !x.IsPublic)
            .ExecuteDeleteAsync(ct);
        // Persistent public controls retain their own source record; invocation arguments still expire after 24 hours.
        await database.BotInteractions.Where(x => x.ExpiresAt <= now &&
            x.State != BotInteractionState.Pending && x.State != BotInteractionState.CancellationRequested &&
            x.State != BotInteractionState.WaitingForInput).ExecuteDeleteAsync(ct);
        if (maintenance is not null) maintenance.NextCleanup = now.AddSeconds(30);
    }

    public async Task CancelInstallationAsync(Guid installationId, CancellationToken ct = default)
    {
        if (database.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Installation cancellation must share the lifecycle transaction.");
        var installation = await database.BotInstallations.SingleAsync(x => x.Id == installationId, ct);
        var pending = await database.BotInteractions.Where(x => x.InstallationId == installationId &&
                                                                (x.State == BotInteractionState.Pending ||
                                                                 x.State == BotInteractionState.CancellationRequested ||
                                                                 x.State == BotInteractionState.WaitingForInput))
            .ToArrayAsync(ct);
        foreach (var interaction in pending)
            if (interaction.Cancel())
                await AppendEventAsync(interaction, installation, ct);
    }

    private async Task<BotInstallation> LockInstallationAsync(Guid id, CancellationToken ct, bool requireActive = true)
    {
        if (!database.Database.IsSqlite())
            await database.BotInstallations.Where(x => x.Id == id).ExecuteUpdateAsync(setters =>
                setters.SetProperty(x => x.Version, x => x.Version), ct);
        var installation = await database.BotInstallations.SingleOrDefaultAsync(x => x.Id == id, ct)
                           ?? throw Error("BotUnavailable", "The bot installation is unavailable.");
        if (requireActive && installation.State != BotInstallationState.Active)
            throw Error("BotInstallationDisabled", "The bot installation is disabled.");
        return installation;
    }

    private async Task<BotInteractionDto> AppendEventAsync(BotInteraction interaction, BotInstallation installation,
        CancellationToken ct, bool privateMutationHeld = false)
    {
        var stream =
            await database.BotInteractionStreams.SingleOrDefaultAsync(x => x.InstallationId == installation.Id, ct);
        if (stream is null)
        {
            stream = new BotInteractionStream(installation.Id);
            database.BotInteractionStreams.Add(stream);
        }

        var dto = await ProjectAsync(interaction, installation, ct, privateMutationHeld);
        database.BotInteractionEvents.Add(new BotInteractionEvent(Guid.NewGuid(), installation.Id, stream.Advance(),
            interaction.Id, interaction.UserId, interaction.ChannelId,
            JsonSerializer.Serialize(DurableInteraction(dto), Json),
            clock.GetUtcNow(), interaction.ExpiresAt));
        return dto;
    }

    private async Task<BotInteractionDto> ProjectAsync(BotInteraction interaction, BotInstallation installation,
        CancellationToken ct,
        bool privateMutationHeld = false)
    {
        var state = interaction.IsPending && interaction.HasReachedDeadline(clock.GetUtcNow())
            ? BotInteractionState.Expired
            : interaction.State;
        var name = await database.Users.AsNoTracking().Where(x => x.Id == installation.BotProfileId)
            .Select(x => x.DisplayName).SingleOrDefaultAsync(ct) ?? "Удалённый бот";
        var rows = await database.BotInteractionResults.AsNoTracking().Where(x => x.InteractionId == interaction.Id)
            .OrderBy(x => x.CreatedAt).ToArrayAsync(ct);
        var messages = new List<BotMessageDto>();
        foreach (var row in rows) messages.Add(await ResultDtoAsync(row, ct));
        // A committed terminal state must not outrun publication of its private bodies and receipts.
        if (!privateMutationHeld) await _privateMessages.Mutation.WaitAsync(ct);
        IReadOnlyList<BotPrivateMessageStore.Entry> privateEntries;
        try
        {
            privateEntries = _privateMessages.ForInteraction(interaction.Id, clock.GetUtcNow());
        }
        finally
        {
            if (!privateMutationHeld) _privateMessages.Mutation.Release();
        }

        messages.AddRange(privateEntries.Select(PrivateDto));
        var presentation = _privateMessages.Presentation(interaction.Id, interaction.Version, clock.GetUtcNow());
        var privateCallback = interaction.Kind == "Callback" && (!interaction.IsPublic || interaction.HasPrivateInput)
            ? _privateMessages.Callback(interaction.Id, clock.GetUtcNow())
            : default;
        return new BotInteractionDto(interaction.Id, installation.Id, installation.BotProfileId, name,
            installation.CommandNamespace,
            interaction.ChannelId, interaction.UserId, interaction.UserDisplayName, interaction.CommandKey,
            JsonSerializer.Deserialize<BotCommandDefinitionDto>(interaction.CommandJson, Json)!,
            JsonSerializer.Deserialize<string>(interaction.ArgumentsJson, Json) ?? "",
            interaction.IsPublic ? "Public" : "Private",
            state.ToString(), interaction.CreatedAt, interaction.ExpiresAt, interaction.ResponseDeadlineAt,
            interaction.Version,
            interaction.Content, interaction.ErrorCode, interaction.PublicMessageId, interaction.Kind,
            messages.FirstOrDefault()?.Message, messages,
            interaction is { IsPublic: true, HasPrivateInput: false }
                ? interaction.CallbackData
                : privateCallback.Data,
            interaction is { IsPublic: true, HasPrivateInput: false, ValuesJson: { } values }
                ? JsonSerializer.Deserialize<string[]>(values, Json)
                : privateCallback.Values, interaction.SourceId,
            interaction.ComponentKey, interaction.SourceVersion,
            interaction.SourcePublicMessageId,
            interaction.OriginInteractionId,
            interaction.OperationId, interaction.RequestId,
            _privateMessages.Context(interaction.Id, clock.GetUtcNow()) ??
            (interaction.ContextJson is { } context
                ? JsonSerializer.Deserialize<BotInvocationContextDto>(context, Json)
                : null),
            _privateMessages.Progress(interaction.Id, interaction.Version, clock.GetUtcNow()),
            presentation?.Form, presentation?.Prompt, presentation?.Notice,
            _privateMessages.Input(interaction.Id, clock.GetUtcNow()));
    }

    private async Task<bool> IsStillAuthorizedAsync(BotInteraction interaction, BotInstallation installation,
        CancellationToken ct, HashSet<(Guid, Guid, Guid, bool)>? allowed = null)
    {
        if (installation.State != BotInstallationState.Active) return false;
        switch (interaction)
        {
            case { HasSelectedText: true, IsPending: true } when _privateMessages.Context(interaction.Id, clock.GetUtcNow()) is null:
            case { HasPrivateInput: true, IsPending: true } when _privateMessages.Input(interaction.Id, clock.GetUtcNow()) is null:
                return false;
        }
        if (interaction.State == BotInteractionState.WaitingForInput &&
            _privateMessages.Presentation(interaction.Id, interaction.Version, clock.GetUtcNow()) is null) return false;
        if (interaction.RequiresCommandValidation)
        {
            // A running command and its continuations keep the definition accepted at invocation.
            var command = JsonSerializer.Deserialize<BotCommandDefinitionDto>(interaction.CommandJson, Json);
            if (command?.Key != interaction.CommandKey || Signature(command) != interaction.CommandSignature) return false;
        }

        if (interaction.SourceId is { } sourceId)
        {
            var source = _privateMessages.Find(sourceId, clock.GetUtcNow())?.Result ??
                         await database.BotInteractionResults.AsNoTracking()
                             .SingleOrDefaultAsync(
                                 x => x.Id == sourceId && !x.Deleted && x.InstallationId == installation.Id, ct);
            if (source is null || source.Deleted || source.InstallationId != installation.Id ||
                (!source.IsPublic && source.UserId != interaction.UserId)) return false;
            if (source.PublicMessageId is { } mid &&
                !await database.Messages.AnyAsync(x => x.Id == mid && !x.IsDeleted, ct)) return false;
        }

        var key = (installation.Id, interaction.UserId, interaction.ChannelId, interaction.IsPublic);
        if (allowed?.Contains(key) == true) return true;
        try
        {
            await MemberTimeoutAccess.RequireAsync(database, interaction.UserId, clock, ct);
            await RequireHumanChannelAsync(interaction.UserId, interaction.ChannelId, ct);
            await RequireInstallationChannelAsync(installation, interaction.ChannelId, Permissions(installation),
                interaction.IsPublic, ct);
            allowed?.Add(key);
            return true;
        }
        catch (TextChannelException)
        {
            return false;
        }
        catch (Rokat.Application.Moderation.AutoModException)
        {
            return false;
        }
    }

    private async Task RequireHumanChannelAsync(Guid userId, Guid channelId, CancellationToken ct,
        bool requireSending = true)
    {
        var channel = await database.Channels.AsNoTracking().SingleOrDefaultAsync(x => x.Id == channelId, ct);
        if (channel is not { Type: ChannelType.Text or ChannelType.ForumPost } ||
            (channel.ArchivedAt.HasValue && requireSending))
            throw Error("ChannelNotFound", "The text channel is unavailable.");
        var permissions = await authorization.GetEffectiveAsync(userId, channelId, ct);
        var read = channel.Type == ChannelType.ForumPost ? Permission.ReadForumHistory : Permission.None;
        var send = channel.Type == ChannelType.ForumPost ? Permission.SendForumReplies : Permission.SendMessages;
        if (!permissions.Has(Permission.ViewChannel | read | (requireSending ? send : Permission.None)))
            throw Error("Forbidden", "The command is unavailable in this channel.");
        if (requireSending && channel.Type == ChannelType.ForumPost)
            await ForumMessageAccess.RequireWriteAsync(database, channel, permissions, ct);
    }

    private async Task RequireInstallationChannelAsync(BotInstallation installation, Guid channelId,
        IReadOnlyList<string> scopes, bool isPublic, CancellationToken ct)
    {
        if (!await BotResourceAccess.ChannelAllowedAsync(database, installation, channelId, ct))
            throw Error("BotPermissionNotGranted", "The bot has no command access in this channel.");
        var permissions = await authorization.GetEffectiveAsync(installation.BotProfileId, channelId, ct);
        var type = await database.Channels.AsNoTracking().Where(x => x.Id == channelId).Select(x => x.Type)
            .SingleOrDefaultAsync(ct);
        var read = type == ChannelType.ForumPost ? Permission.ReadForumHistory : Permission.None;
        var send = type == ChannelType.ForumPost ? Permission.SendForumReplies : Permission.SendMessages;
        if (!permissions.Has(Permission.ViewChannel | read) || (isPublic &&
                                                                (!scopes.Contains(BotPermissions.MessagesSend) ||
                                                                 !permissions.Has(send))))
            throw Error("BotPermissionNotGranted", "The bot has no requested response access in this channel.");
    }

    private static BotAccessContext ReadContext(BotPrincipal actor, BotInstallation installation,
        BotAccessContext context)
    {
        var active = BotResourceAccess.RequireActiveGrant(installation, actor,
            "The bot session no longer has this grant.");
        return context with { Permissions = Permissions(active) };
    }

    private async Task<bool> IsOnlineAsync(BotInstallation installation, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var activeSince = now.AddSeconds(-45);
        return presence.IsOnline(installation.Id) && await database.BotSessions.AsNoTracking().AnyAsync(x =>
            x.InstallationId == installation.Id && x.AuthorizationGeneration == installation.AuthorizationGeneration &&
            x.RevokedAt == null && x.ExpiresAt > now && x.LastActivityAt > activeSince, ct);
    }

    private async Task LockInteractionChannelAsync(Guid channelId, CancellationToken ct)
    {
        await ForumMessageAccess.LockParentAsync(database, channelId, ct);
        await database.LockChannelSequenceAsync(channelId, ct);
    }

    private async Task RequireInteractionQueueAsync(Guid installationId, CancellationToken ct,
        Guid replacingInteractionId = default)
    {
        if (await database.BotInteractions.CountAsync(x =>
                x.InstallationId == installationId && x.Id != replacingInteractionId &&
                (x.State == BotInteractionState.Pending || x.State == BotInteractionState.CancellationRequested ||
                 x.State == BotInteractionState.WaitingForInput), ct) >= 256)
            throw Error("RateLimited", "The pending interaction queue is full.");
    }

    private async Task<bool> CanReceiveAsync(BotAccessContext context, Guid channelId, CancellationToken ct)
    {
        if (context.Channels.Contains(channelId)) return true;
        var parent = await database.Channels.AsNoTracking()
            .Where(x => x.Id == channelId && x.Type == ChannelType.ForumPost)
            .Select(x => x.ParentId).SingleOrDefaultAsync(ct);
        return parent is { } id && context.Channels.Contains(id);
    }

    private async Task RequireCurrentScopeAsync(BotAccessContext context, Guid channelId, CancellationToken ct)
    {
        if (!await CanReceiveAsync(context, channelId, ct))
            throw Error("BotPermissionNotGranted", "The command grant is unavailable.");
    }

    private static void RequireHuman(SessionPrincipal actor)
    {
        if (actor.IsBot || actor.UserId == Guid.Empty)
            throw Error("Forbidden", "A normal profile session is required.");
    }
}
