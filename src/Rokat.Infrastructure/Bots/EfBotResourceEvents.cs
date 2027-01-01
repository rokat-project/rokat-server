using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Channels;
using Rokat.Contracts;
using Rokat.Domain.Bots;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Persistence;
using Permission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Infrastructure.Bots;

/// <summary>Projects subscribed resource changes using current grants instead of replaying historical private payloads.</summary>
public sealed class EfBotResourceEvents(
    RokatDbContext database,
    EfBotResourceService resources,
    IChannelAuthorizationStore authorization,
    IChatFeatureStore chat,
    ForumService forums,
    TextChannelService text,
    IBotResourceEphemeralSource ephemeral,
    IBotInteractionService interactions,
    IBotAccessStore access,
    TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly Dictionary<string, string> RequiredScopes =
        new(StringComparer.Ordinal)
        {
            ["messages"] = "messages.read",
            ["reactions"] = "messages.read",
            ["files"] = "files.read",
            ["polls"] = "messages.read",
            ["pins"] = "pins.manage",
            ["forums"] = "messages.read",
            ["channels"] = "",
            ["members"] = "members.read",
            ["roles"] = "roles.assign",
            ["presence"] = "members.read",
            ["typing"] = "messages.read",
            ["voice"] = "voice.read",
            ["media"] = "voice.read",
            ["installation"] = "",
            ["interactions"] = ""
        };

    public async Task<BotUpdatePageDto> UpdatesAsync(BotPrincipal actor, string? cursor, CancellationToken ct)
    {
        var installation = await RequireAnyAsync(actor, ct);
        Dictionary<string, long> positions;
        try
        {
            positions = BotUpdateCursor.Decode(cursor, Json);
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            throw Error("InvalidRequest");
        }

        var marker = "installation:" + installation.Id.ToString("N");
        if (!positions.TryGetValue(marker, out var generation) || generation != installation.AuthorizationGeneration)
            positions.Clear();
        positions[marker] = installation.AuthorizationGeneration;
        const string ephemeralEpochKey = "ephemeralEpoch";
        if (positions.GetValueOrDefault(ephemeralEpochKey, -1) != ephemeral.Epoch)
        {
            foreach (var key in positions.Keys.Where(key => key.StartsWith("ephemeral:", StringComparison.Ordinal))
                         .ToArray())
                positions.Remove(key);
            positions[ephemeralEpochKey] = ephemeral.Epoch;
        }
        var updates = new List<BotUpdateDto>();
        var commandsHaveMore = false;
        const string commandCursor = "commands";
        if (!positions.TryGetValue(commandCursor, out var afterCommand))
        {
            var pending = await interactions.GetSnapshotAsync(actor, ct);
            updates.AddRange(pending.Interactions
                .Where(x => x.State is "Pending" or "CancellationRequested" or "WaitingForInput")
                .Select(x => new BotUpdateDto(x.Kind == "Callback" ? "callback" : "command", x)));
            positions[commandCursor] = pending.CurrentSequence;
        }
        else
        {
            try
            {
                var page = await interactions.GetEventsAsync(actor, afterCommand, 100, ct);
                updates.AddRange(page.Events.Select(x => x.Interaction)
                    .Select(x => new BotUpdateDto(x.Kind == "Callback" ? "callback" : "command", x)));
                positions[commandCursor] = page.NextAfter;
                commandsHaveMore = page.HasMore;
            }
            catch (TextChannelException exception) when (exception.Code == "SnapshotRequired")
            {
                var pending = await interactions.GetSnapshotAsync(actor, ct);
                updates.AddRange(pending.Interactions
                    .Where(x => x.State is "Pending" or "CancellationRequested" or "WaitingForInput")
                    .Select(x => new BotUpdateDto(x.Kind == "Callback" ? "callback" : "command", x)));
                positions[commandCursor] = pending.CurrentSequence;
            }
        }

        var current = await access.RequireRuntimeAsync(actor, ct);
        // A grant can retain an ID after human or bot channel deletion. Missing resources
        // must not prevent unrelated commands and room updates from being delivered.
        var grantedIds = current.Channels.ToArray();
        var existingIds = await database.Channels.AsNoTracking().Where(x => grantedIds.Contains(x.Id))
            .Select(x => x.Id).ToArrayAsync(ct);
        var targets = existingIds.Order().Append(Guid.Empty).ToArray();
        var activeScopes = targets.Select(x => x.ToString("N")).ToHashSet(StringComparer.Ordinal);
        foreach (var stale in positions.Keys.Where(x => (x.StartsWith("scope:", StringComparison.Ordinal) &&
                                                         !activeScopes.Contains(x[6..])) ||
                                                        (x.StartsWith("ephemeral:", StringComparison.Ordinal) &&
                                                         (x.Length < 43 ||
                                                          !activeScopes.Contains(x.Substring(10, 32))))).ToArray())
            positions.Remove(stale);
        var offset = (int)(positions.GetValueOrDefault("offset") % Math.Max(1, targets.Length));
        var remaining = (int)Math.Min(targets.Length, positions.GetValueOrDefault("scanRemaining"));
        var scopeHasMore = false;
        var journal = await ReadJournalBoundsAsync(ct);
        var latest = journal.Current;
        var shared = positions.TryGetValue("sharedAfter", out var sharedAfter);
        // A reconnect may resume mid-scan after a change in a scope already visited.
        // Keep the offset for fairness, but cover a full rotation against the new boundary.
        const string scanThrough = "scanThrough";
        if (shared)
        {
            // A grant can be too large even after compression. In that case all scopes share
            // a completed watermark. Drain each scope up to a fixed boundary before advancing it.
            if (positions.GetValueOrDefault("grantVersion") != installation.Version ||
                positions.GetValueOrDefault("targetCount") != targets.Length ||
                sharedAfter < journal.RemovedThrough || sharedAfter > latest)
            {
                sharedAfter = Math.Clamp(sharedAfter, journal.RemovedThrough, latest);
                positions = SharedCheckpoint(marker, installation, positions[commandCursor], sharedAfter, targets.Length);
                offset = remaining = 0;
            }
            if (remaining == 0) remaining = targets.Length;
            else if (positions.TryGetValue(scanThrough, out var boundary))
                journal = journal with { Current = Math.Clamp(boundary, sharedAfter, latest) };
        }
        else if (remaining == 0 || !positions.TryGetValue(scanThrough, out var previous) || previous != journal.Current)
            remaining = targets.Length;
        var count = Math.Min(remaining, 16);
        var advanced = false;
        for (var n = 0; n < count; n++)
        {
            var scope = targets[(offset + n) % targets.Length];
            var key = "scope:" + scope.ToString("N");
            var updateStart = updates.Count;
            try
            {
                if (!positions.TryGetValue(key, out var after))
                {
                    if (!shared || positions.ContainsKey("refresh"))
                    {
                        var snapshot = await SnapshotAsync(actor, installation, scope, journal.Current, ct);
                        updates.Add(new BotUpdateDto("snapshot", ResourceEvent: new BotResourceEventDto(Guid.NewGuid(),
                            scope, snapshot.CurrentSequence,
                            "snapshot", snapshot.CurrentSequence, clock.GetUtcNow(), snapshot.Resources)));
                    }
                    after = shared ? sharedAfter : journal.Current;
                }

                var page = await ReadAsync(actor, installation, scope, after, 100, journal, ct);
                if (page.SnapshotRequired)
                {
                    var snapshot = await SnapshotAsync(actor, installation, scope, journal.Current, ct);
                    updates.Add(new BotUpdateDto("snapshot", ResourceEvent: new BotResourceEventDto(Guid.NewGuid(),
                        scope, snapshot.CurrentSequence,
                        "snapshot", snapshot.CurrentSequence, clock.GetUtcNow(), snapshot.Resources)));
                    positions[key] = snapshot.CurrentSequence;
                    continue;
                }

                updates.AddRange(page.Events.Select(x => new BotUpdateDto(x.Type, ResourceEvent: x)));
                foreach (var state in page.EphemeralEvents ?? [])
                {
                    var stateKey = "ephemeral:" + scope.ToString("N") + ":" + state.Type;
                    if (positions.GetValueOrDefault(stateKey, -1) == state.ResourceVersion) continue;
                    updates.Add(new BotUpdateDto(state.Type, ResourceEvent: state));
                    if (!shared) positions[stateKey] = state.ResourceVersion;
                }

                advanced |= page.NextAfter > after;
                if (shared)
                {
                    if (!page.HasMore)
                    {
                        positions.Remove(key);
                        continue;
                    }
                    // Finish this scope on the next page. Only its partial position is needed.
                    positions[key] = page.NextAfter;
                    count = n;
                    break;
                }
                positions[key] = page.NextAfter;
                scopeHasMore |= page.HasMore;
            }
            catch (TextChannelException exception) when (scope != Guid.Empty &&
                                                         exception.Code is "ChannelNotFound"
                                                             or "BotPermissionNotGranted" or "Forbidden")
            {
                // Revalidate installation/session revocation even when the channel vanished
                // between target discovery and projection. Never hide an authorization failure.
                await access.RequireRuntimeAsync(actor, ct);
                if (await database.Channels.AsNoTracking().AnyAsync(x => x.Id == scope, ct)) throw;
                updates.RemoveRange(updateStart, updates.Count - updateStart);
                positions.Remove(key);
                foreach (var ephemeralKey in positions.Keys.Where(x =>
                                 x.StartsWith("ephemeral:" + scope.ToString("N") + ":", StringComparison.Ordinal))
                             .ToArray())
                    positions.Remove(ephemeralKey);
            }
        }

        // Retention may have deleted unread rows after the bounds query. Discard the whole page
        // and retry from its original checkpoint before acknowledging any gap.
        if (advanced && cursor is not null && await WasTrimmedAsync(journal, ct))
            return new BotUpdatePageDto([], cursor, true);

        positions["offset"] = (offset + count) % Math.Max(1, targets.Length);
        // Keep rotating until a full pass has covered every scope without leaving a partial page.
        positions["scanRemaining"] = scopeHasMore ? targets.Length : remaining - count;
        if (positions["scanRemaining"] > 0) positions[scanThrough] = journal.Current;
        else positions.Remove(scanThrough);
        if (shared && positions["scanRemaining"] == 0)
        {
            positions["sharedAfter"] = journal.Current;
            positions.Remove("refresh");
        }
        var next = BotUpdateCursor.TryEncode(positions, Json);
        if (next is not null)
            return new BotUpdatePageDto(updates, next,
                commandsHaveMore || positions["scanRemaining"] > 0 || journal.Current < latest);

        // Restart at the earliest delivered position. Replaying a change is safe, whereas
        // dropping individual positions and replacing them with current snapshots loses events.
        var earliest = positions.Where(pair => pair.Key.StartsWith("scope:", StringComparison.Ordinal))
            .Select(pair => pair.Value).DefaultIfEmpty(journal.Current).Min();
        var checkpoint = SharedCheckpoint(marker, installation, positions[commandCursor], earliest, targets.Length);
        return new BotUpdatePageDto(updates, BotUpdateCursor.TryEncode(checkpoint, Json)!, true);
    }

    private static Dictionary<string, long> SharedCheckpoint(string marker, BotInstallation installation,
        long commands, long after, int targetCount) => new()
        {
            [marker] = installation.AuthorizationGeneration,
            ["commands"] = commands,
            ["sharedAfter"] = after,
            ["grantVersion"] = installation.Version,
            ["targetCount"] = targetCount,
            ["refresh"] = 1
        };

    private async Task<BotResourceEventsDto> ReadAsync(BotPrincipal actor, BotInstallation installation,
        Guid scopeId, long after, int limit, JournalBounds journal, CancellationToken ct)
    {
        if (after < 0 || limit is < 1 or > 100) throw Error("InvalidRequest");
        var categories = DeclaredCategories(JsonSerializer.Deserialize<string[]>(installation.PermissionsJson) ?? []);
        if (scopeId != Guid.Empty && scopeId != actor.InstallationId &&
            !await BotResourceAccess.ChannelAllowedAsync(database, installation, scopeId, ct))
            throw Error("BotPermissionNotGranted");
        var current = journal.Current;
        if (after > current) return new BotResourceEventsDto([], current, current, false, true);
        if (after < journal.RemovedThrough) return new BotResourceEventsDto([], after, current, false, true);
        // Forum consent also covers its message spaces. Replay them through the parent's
        // cursor so a forum with many topics does not need one persisted cursor per topic.
        var postIds = database.Channels.Where(x => x.Type == ChannelType.ForumPost && x.ParentId == scopeId)
            .Select(x => x.Id);
        var rows = await database.BotResourceEvents.AsNoTracking().Where(x =>
                x.Sequence > after && x.Sequence <= current &&
                (x.ScopeId == scopeId || x.ScopeId == Guid.Empty || postIds.Contains(x.ScopeId) ||
                 (scopeId == Guid.Empty && (x.Category == "channels" ||
                     x.Category == "forums" && x.Change == "Deleted")))).OrderBy(x => x.Sequence).Take(limit)
            .ToArrayAsync(ct);
        var scopes =
            (JsonSerializer.Deserialize<string[]>(installation.PermissionsJson) ?? [])
            .ToHashSet(StringComparer.Ordinal);
        var forumScope = scopeId != Guid.Empty && await database.Channels.AsNoTracking()
            .AnyAsync(x => x.Id == scopeId && (x.Type == ChannelType.Forum || x.Type == ChannelType.ForumPost), ct);
        var results = new List<BotResourceEventDto>();
        foreach (var row in rows)
        {
            if (!categories.Contains(row.Category) ||
                !RequiredScopes.TryGetValue(row.Category, out var required)) continue;
            if (forumScope && row.Category is "messages" or "reactions" or "typing" or "polls")
                required = "messages.read";
            if (required.Length > 0 && !scopes.Contains(required)) continue;
            var payload = await ProjectAsync(actor, installation, scopeId, row, ct);
            if (payload is null) continue;

            var json = JsonSerializer.SerializeToElement(payload, Json);
            var version = row.ResourceVersion;
            if ((json.TryGetProperty("version", out var revision) ||
                 json.TryGetProperty("profileVersion", out revision)) &&
                revision.TryGetInt64(out var currentVersion)) version = currentVersion;
            var eventScope = json.TryGetProperty("channelId", out var channelId) &&
                             channelId.TryGetGuid(out var contentScope)
                ? contentScope
                : scopeId;
            results.Add(new BotResourceEventDto(row.EventId, eventScope, row.Sequence,
                row.Category + "." + row.Change, version, row.OccurredAt, json));
        }

        var currentCategories = categories
            .Where(x => RequiredScopes[x].Length == 0 || scopes.Contains(RequiredScopes[x]) || (forumScope &&
                x is "messages" or "reactions" or "typing" or "polls" && scopes.Contains("messages.read")))
            .ToHashSet(StringComparer.Ordinal);
        var transient = (await ephemeral.ReadAsync(actor, scopeId, currentCategories, ct)).ToList();
        if (scopeId == actor.InstallationId && currentCategories.Contains("interactions"))
        {
            var snapshot = await interactions.GetSnapshotAsync(actor, ct);
            transient.Add(new BotResourceEventDto(Guid.NewGuid(), scopeId, snapshot.CurrentSequence,
                "interactions.Snapshot", snapshot.CurrentSequence,
                clock.GetUtcNow(), JsonSerializer.SerializeToElement(snapshot, Json)));
        }

        var next = rows.Length < limit ? current : rows[^1].Sequence;
        return new BotResourceEventsDto(results, next, current, next < current, EphemeralEvents: transient);
    }

    private async Task<BotResourceSnapshotDto> SnapshotAsync(BotPrincipal actor, BotInstallation installation,
        Guid scopeId, long sequence, CancellationToken ct)
    {
        var scopes = JsonSerializer.Deserialize<string[]>(installation.PermissionsJson) ?? [];
        object value;
        if (scopeId == Guid.Empty)
        {
            value = new
            {
                Roles = scopes.Contains("roles.assign") ? await resources.RolesAsync(actor, ct) : [],
                Members = scopes.Contains("members.read") ? await resources.MembersAsync(actor, null, 100, ct) : null,
                Channels = await resources.ChannelsAsync(actor, ct),
                Ephemeral = await ephemeral.ReadAsync(actor, scopeId, DeclaredCategories(scopes), ct)
            };
        }
        else if (scopeId == actor.InstallationId)
        {
            value = new
            {
                installation.Id,
                State = installation.State.ToString(),
                installation.Version,
                installation.AuthorizationGeneration,
                Interactions = await interactions.GetSnapshotAsync(actor, ct)
            };
        }
        else
        {
            if (!await BotResourceAccess.ChannelAllowedAsync(database, installation, scopeId, ct))
                throw Error("BotPermissionNotGranted");
            var permissions = await authorization.GetEffectiveAsync(actor.UserId, scopeId, ct);
            if (!permissions.Has(Permission.ViewChannel)) throw Error("BotPermissionNotGranted");
            var channel = await database.Channels.AsNoTracking().SingleOrDefaultAsync(x => x.Id == scopeId, ct) ??
                          throw Error("ChannelNotFound");
            value = new
            {
                channel.Id,
                channel.Name,
                Type = channel.Type.ToString(),
                channel.Version,
                channel.EventSequence,
                channel.ArchivedAt,
                Posts = channel.Type == ChannelType.Forum && scopes.Contains("messages.read")
                    ? await forums.ListAsync(actor.UserId, scopeId, null, null, null, null, 100, ct: ct)
                    : null,
                Messages = channel.AcceptsText && scopes.Contains("messages.read")
                    ? await text.GetHistoryAsync(actor.UserId, scopeId, null, 100, ct)
                    : null,
                Pins = channel.AcceptsText && permissions.CanRead && scopes.Contains("pins.manage")
                    ? await chat.GetPinsAsync(actor.UserId, scopeId, ct)
                    : [],
                Files = scopes.Contains("files.read") ? await FileSnapshotAsync(scopeId, ct) : [],
                Ephemeral = await ephemeral.ReadAsync(actor, scopeId, DeclaredCategories(scopes), ct)
            };
        }

        return new BotResourceSnapshotDto(scopeId, sequence,
            JsonSerializer.SerializeToElement(value, Json));
    }

    private async Task<object?> ProjectAsync(BotPrincipal actor, BotInstallation installation, Guid requestedScope,
        BotResourceEvent row, CancellationToken ct)
    {
        try
        {
            switch (row.Category)
            {
                case "installation":
                    return row.ResourceId == actor.InstallationId
                        ? new
                        {
                            installation.Id,
                            installation.Version,
                            State = installation.State.ToString(),
                            installation.AuthorizationGeneration
                        }
                        : null;
                case "roles":
                    if (requestedScope != Guid.Empty) return null;
                    var selectedRoles = JsonSerializer.Deserialize<Guid[]>(installation.ManageableRoleIdsJson) ?? [];
                    if (row.Change == "AssignmentChanged")
                    {
                        var member = await database.Users.AsNoTracking()
                            .Where(x => x.Id == row.ResourceId && !x.IsAnonymized)
                            .Select(x => new { x.Id, x.DisplayName, x.ProfileVersion }).SingleOrDefaultAsync(ct);
                        if (member is null) return null;
                        return new
                        {
                            Member = member,
                            RoleIds = await database.UserRoles.AsNoTracking().Where(x => x.UserId == member.Id)
                                .Select(x => x.RoleId).Where(id => selectedRoles.Contains(id)).ToArrayAsync(ct)
                        };
                    }

                    if (!selectedRoles.Contains(row.ResourceId)) return null;
                    var role = await database.Roles.AsNoTracking()
                        .SingleOrDefaultAsync(x => x.Id == row.ResourceId && x.IncomingWebhookId == null, ct);
                    return role is null
                        ? new { Id = row.ResourceId, Deleted = true }
                        : new BotRoleDefinitionDto(role.Id, role.Name, (long)role.PermissionMask, role.Version,
                            role.Position, role.Color);
                case "members":
                    if (requestedScope != Guid.Empty) return null;
                    var user = await database.Users.AsNoTracking().Where(x => x.Id == row.ResourceId && !x.IsAnonymized)
                        .Select(x => new { x.Id, x.DisplayName, x.ProfileVersion, x.AboutMe, x.CustomStatus })
                        .SingleOrDefaultAsync(ct);
                    return user is null ? new { Id = row.ResourceId, Deleted = true } : user;
                case "files":
                    if (requestedScope == Guid.Empty) return null;
                    var attachment = await (from a in database.MessageAttachments.AsNoTracking()
                                            join m in database.Messages.AsNoTracking() on a.MessageId equals m.Id
                                            join f in database.FileObjects.AsNoTracking() on a.FileId equals f.FileId
                                            where (row.Change == "Created"
                                                      ? a.AttachmentId == row.ResourceId
                                                      : a.FileId == row.ResourceId) && (m.ChannelId == requestedScope ||
                                                                                        database.Channels.Any(channel =>
                                                                                            channel.Id == m.ChannelId &&
                                                                                            channel.Type == ChannelType.ForumPost &&
                                                                                            channel.ParentId == requestedScope)) &&
                                                  !m.IsDeleted && f.State == FileObjectState.Ready
                                            select new { m.ChannelId, a.AttachmentId, a.FileId, a.DisplayName, a.ContentType, f.Size })
                        .FirstOrDefaultAsync(ct);
                    return attachment;
                case "channels":
                    if (requestedScope == Guid.Empty && row.Change == "Deleted")
                    {
                        var explicitChannels = JsonSerializer.Deserialize<Guid[]>(installation.ChannelsJson) ?? [];
                        var knownCreated = await database.BotCreatedResources.AnyAsync(
                            x => x.InstallationId == installation.Id && x.ResourceId == row.ResourceId &&
                                 x.Kind == "Channel", ct);
                        return explicitChannels.Contains(row.ResourceId) || knownCreated
                            ? new { Id = row.ResourceId, Deleted = true }
                            : null;
                    }

                    if (requestedScope != row.ResourceId) return null;
                    var channel = await database.Channels.AsNoTracking().Where(x => x.Id == row.ResourceId)
                        .Select(x => new { x.Id, x.Name, x.Type, x.ParentId, x.Position, x.ArchivedAt, x.Version })
                        .SingleOrDefaultAsync(ct);
                    return channel;
                case "forums":
                    if (row.ScopeId == requestedScope)
                        return row.Change == "Deleted"
                            ? new { Id = row.ResourceId, Deleted = true }
                            : await forums.ReadSnapshotAsync(actor.UserId, row.ResourceId, ct);

                    if (requestedScope != Guid.Empty || row.Change != "Deleted") return null;
                    // A directly granted topic disappears from the polled scopes, but its deletion is
                    // recorded by the parent forum. Deliver it by the saved topic ID in the common stream.
                    var grantedChannels = JsonSerializer.Deserialize<Guid[]>(installation.ChannelsJson) ?? [];
                    if (!grantedChannels.Contains(row.ResourceId)) return null;
                    // A live explicit parent grant already receives the same row through its own scope.
                    if (grantedChannels.Contains(row.ScopeId) &&
                        await database.Channels.AsNoTracking().AnyAsync(x => x.Id == row.ScopeId, ct)) return null;
                    return new { Id = row.ResourceId, Deleted = true };
                case "messages":
                case "reactions":
                case "pins":
                case "polls":
                    var message = await database.Messages.AsNoTracking()
                        .SingleOrDefaultAsync(x => x.Id == row.ResourceId, ct);
                    if (message is null || message.Kind == MessageKind.AutoModAlert ||
                        (message.ChannelId != requestedScope && !await database.Channels.AnyAsync(forumChannel =>
                            forumChannel.Id == message.ChannelId && forumChannel.Type == ChannelType.ForumPost &&
                            forumChannel.ParentId == requestedScope, ct))) return null;
                    if (message.IsDeleted)
                        return new { message.Id, message.ChannelId, Deleted = true, message.Version };
                    return row.Category switch
                    {
                        "polls" => await chat.GetPollAsync(actor.UserId, message.ChannelId, message.Id, ct),
                        "pins" => new
                        {
                            message.Id,
                            message.ChannelId,
                            Pinned = await database.MessagePins.AnyAsync(
                                x => x.MessageId == message.Id && x.ChannelId == message.ChannelId, ct)
                        },
                        _ => await chat.GetMessageAsync(actor.UserId, message.ChannelId, message.Id, ct)
                    };
                default: return null;
            }
        }
        catch (TextChannelException e) when (e.Code is "Forbidden" or "MessageNotFound" or "ForumPostNotFound"
                                                 or "ChannelNotFound")
        {
            return null;
        }
    }

    private static HashSet<string> DeclaredCategories(IReadOnlyList<string> scopes)
    {
        return RequiredScopes.Where(x => x.Value.Length == 0 || scopes.Contains(x.Value)).Select(x => x.Key)
            .ToHashSet(StringComparer.Ordinal);
    }

    private async Task<IReadOnlyList<object>> FileSnapshotAsync(Guid scopeId, CancellationToken ct)
    {
        var rows = await (from a in database.MessageAttachments.AsNoTracking()
                          join m in database.Messages.AsNoTracking() on a.MessageId equals m.Id
                          join f in database.FileObjects.AsNoTracking() on a.FileId equals f.FileId
                          where (m.ChannelId == scopeId || database.Channels.Any(channel => channel.Id == m.ChannelId &&
                                                                                            channel.Type == ChannelType.ForumPost &&
                                                                                            channel.ParentId == scopeId)) &&
                                !m.IsDeleted && f.State == FileObjectState.Ready
                          orderby m.Sequence descending, a.Position
                          select new
                          {
                              m.ChannelId,
                              a.AttachmentId,
                              a.FileId,
                              a.DisplayName,
                              a.ContentType,
                              f.Size,
                              m.Id,
                              m.Sequence
                          }).Take(100).ToArrayAsync(ct);
        return (object[])[.. rows];
    }

    private async Task<BotInstallation> RequireAnyAsync(BotPrincipal actor, CancellationToken ct)
    {
        await access.RequireRuntimeAsync(actor, ct);
        return await database.BotInstallations.AsNoTracking()
                   .SingleOrDefaultAsync(x => x.Id == actor.InstallationId, ct)
               ?? throw Error("BotCredentialsInvalid");
    }

    private async Task<JournalBounds> ReadJournalBoundsAsync(CancellationToken ct)
    {
        var current = await database.BotResourceEvents.Select(x => (long?)x.Sequence).MaxAsync(ct) ?? 0;
        // A concurrent append belongs to the next page, including the first append to an empty journal.
        var removed = await database.BotJournalState.Select(x => (long?)x.ResourceVersion).SingleOrDefaultAsync(ct) ?? 0;
        return new JournalBounds(Math.Max(current, removed), removed);
    }

    private readonly record struct JournalBounds(long Current, long RemovedThrough);

    private Task<bool> WasTrimmedAsync(JournalBounds journal, CancellationToken ct) =>
        database.BotJournalState.AnyAsync(row => row.ResourceVersion > journal.RemovedThrough, ct);

    private static TextChannelException Error(string code)
    {
        return new TextChannelException(code, "The event stream is unavailable or outside the current subscription.");
    }
}
