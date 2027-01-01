using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Rokat.Infrastructure.Operations;

public sealed partial class ServiceDataRetentionStore
{
    [Flags]
    private enum ReferenceKind
    {
        User = 1, File = 2, Restriction = 4, Ban = 8, Timeout = 16, Device = 32, Emoji = 64
    }

    /// <summary>Collects references once per purge while the serializable transaction is held.</summary>
    private async Task<RetentionReferences> ReadReferencesAsync(DateTimeOffset now, DateTimeOffset serviceCutoff,
        DateTimeOffset logCutoff, DateTimeOffset deviceCutoff, CancellationToken ct)
    {
        var references = new RetentionReferences();
        // Without a reference index, one streaming pass is needed to prevent concurrent writes
        // from invalidating the deletion decision. Avoid that pass when nothing is eligible.
        (ReferenceKind Kind, IQueryable<Guid> Query)[] candidates =
        [
            // Earlier purge stages can remove device rows and clear timeout details,
            // making an anonymized profile eligible later in this same transaction.
            (ReferenceKind.User, database.Users.Where(x => x.IsAnonymized).Select(x => x.Id)),
            (ReferenceKind.File, RetirableFiles().Select(x => x.FileId)),
            (ReferenceKind.Restriction, database.MediaRestrictions.Where(x =>
                (x.RevokedAt < serviceCutoff || x.ExpiresAt < serviceCutoff) &&
                !database.MediaCommandReceipts.Any(r => r.RestrictionId == x.Id)).Select(x => x.Id)),
            (ReferenceKind.Ban, database.BanRules.Where(x => (x.RevokedAt < logCutoff || x.ExpiresAt < logCutoff) &&
                !database.BanCommandReceipts.Any(r => r.BanId == x.Id)).Select(x => x.Id)),
            (ReferenceKind.Timeout, database.MemberTimeouts.Where(x => (x.EndedAt ?? x.ExpiresAt) < serviceCutoff &&
                !database.AutoModDeliveries.Any(d => d.UserId == x.UserId && d.CompletedAt == null)).Select(x => x.UserId)),
            (ReferenceKind.Device, RetirableDevices(now, deviceCutoff).Select(x => x.Id)),
            (ReferenceKind.Emoji, database.ServerEmojis.Where(x => x.DeletedAt < serviceCutoff &&
                !database.AuditEntries.Any(a => a.TargetId == x.Id)).Select(x => x.Id))
        ];

        // Keep only potentially deletable IDs in memory. Historical payloads can contain
        // arbitrarily many unrelated message, channel and request IDs.
        foreach (var (kind, query) in candidates)
            await references.AddCandidatesAsync(kind, query, ct);

        const ReferenceKind messageKinds = ReferenceKind.User | ReferenceKind.File | ReferenceKind.Emoji;
        const ReferenceKind reactionKinds = ReferenceKind.User | ReferenceKind.Emoji;
        const ReferenceKind eventKinds = messageKinds | ReferenceKind.Restriction | ReferenceKind.Ban;
        const ReferenceKind allKinds = eventKinds | ReferenceKind.Timeout | ReferenceKind.Device;
        if (references.HasCandidates(messageKinds))
            await foreach (var json in database.MessageCommandReceipts.AsNoTracking().Select(x => x.ResultPayload)
                               .AsAsyncEnumerable().WithCancellation(ct))
                references.ReadJson(json, messageKinds);
        if (references.HasCandidates(reactionKinds))
            await foreach (var json in database.ReactionCommandReceipts.AsNoTracking().Select(x => x.ResultPayload)
                               .AsAsyncEnumerable().WithCancellation(ct))
                references.ReadJson(json, reactionKinds);
        if (references.HasCandidates(allKinds))
            await foreach (var json in database.AutoModReceipts.AsNoTracking().Select(x => x.ResultJson)
                               .AsAsyncEnumerable().WithCancellation(ct))
                references.ReadJson(json, allKinds);
        if (references.HasCandidates(eventKinds))
            await foreach (var json in database.EventLog.AsNoTracking().Where(x => x.Payload != null).Select(x => x.Payload!)
                               .AsAsyncEnumerable().WithCancellation(ct))
                references.ReadJson(json, eventKinds);
        if (references.HasCandidates(ReferenceKind.User))
            await foreach (var json in database.Messages.AsNoTracking().Select(x => x.MentionedProfileIdsJson)
                               .AsAsyncEnumerable().WithCancellation(ct))
                references.ReadJson(json, ReferenceKind.User);

        // Emoji references have a defined markup syntax in text fields. Skip these
        // potentially large text scans when no deleted emoji can be reclaimed.
        if (!references.HasCandidates(ReferenceKind.Emoji)) return references;
        await foreach (var value in database.Messages.AsNoTracking().Where(x => x.Content.Contains(":server:"))
                           .Select(x => x.Content).AsAsyncEnumerable().WithCancellation(ct))
            references.ReadEmoji(value);
        await foreach (var value in database.MessageReactions.AsNoTracking().Where(x => x.Emoji.Contains(":server:"))
                           .Select(x => x.Emoji).AsAsyncEnumerable().WithCancellation(ct))
            references.ReadEmoji(value);
        await foreach (var value in database.ForumSettings.AsNoTracking().Where(x => x.DefaultReactionEmoji != null)
                           .Select(x => x.DefaultReactionEmoji!).AsAsyncEnumerable().WithCancellation(ct))
            references.ReadEmoji(value);
        await foreach (var value in database.ReactionCommandReceipts.AsNoTracking().Select(x => x.Emoji)
                           .AsAsyncEnumerable().WithCancellation(ct))
            references.ReadEmoji(value);
        await foreach (var value in database.AutoModEvents.AsNoTracking().Where(x => x.Content != null)
                           .Select(x => x.Content!).AsAsyncEnumerable().WithCancellation(ct))
            references.ReadEmoji(value);
        return references;
    }

    /// <summary>Tracks deletable identities by kind and removes IDs still held by a retained payload.</summary>
    private sealed class RetentionReferences
    {
        private readonly Dictionary<ReferenceKind, HashSet<Guid>> _unreferenced = Enum.GetValues<ReferenceKind>()
            .ToDictionary(kind => kind, _ => new HashSet<Guid>());
        private ReferenceKind _unknown;

        internal bool HasCandidates(ReferenceKind kinds) =>
            _unreferenced.Any(pair => (kinds & pair.Key) != 0 && (_unknown & pair.Key) == 0 && pair.Value.Count > 0);

        internal bool Contains(ReferenceKind kind, Guid id) =>
            (_unknown & kind) != 0 || !_unreferenced[kind].Contains(id);

        internal async Task AddCandidatesAsync(ReferenceKind kind, IQueryable<Guid> candidates, CancellationToken ct)
        {
            await foreach (var id in candidates.AsAsyncEnumerable().WithCancellation(ct))
                _unreferenced[kind].Add(id);
        }

        internal void ReadJson(string? json, ReferenceKind kinds)
        {
            if (json is null) return;
            try
            {
                using var document = JsonDocument.Parse(json);
                ReadElement(document.RootElement, null, kinds);
            }
            catch (JsonException)
            {
                // An unreadable payload may contain references. Keep candidates until repaired
                // or until the payload itself expires.
                _unknown |= kinds;
            }
        }

        private void ReadElement(JsonElement element, string? property, ReferenceKind kinds)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var item in element.EnumerateObject())
                    {
                        if (Guid.TryParse(item.Name, out var key)) Remove(kinds, key);
                        ReadElement(item.Value, item.Name, kinds);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                        ReadElement(item, property, kinds);
                    break;
                case JsonValueKind.String:
                    var value = element.GetString();
                    if (value is null) break;
                    if ((kinds & ReferenceKind.Emoji) != 0) ReadEmoji(value);
                    // Text fields may contain GUIDs that are not references. Other exact GUID
                    // values are retained conservatively, including unknown future fields.
                    if (property is not null && (property.Equals("Content", StringComparison.OrdinalIgnoreCase) ||
                        property.Equals("Name", StringComparison.OrdinalIgnoreCase) ||
                        property.Equals("DisplayName", StringComparison.OrdinalIgnoreCase) ||
                        property.Equals("AuthorDisplayName", StringComparison.OrdinalIgnoreCase) ||
                        property.Equals("Text", StringComparison.OrdinalIgnoreCase) ||
                        property.Equals("Description", StringComparison.OrdinalIgnoreCase) ||
                        property.Equals("Reason", StringComparison.OrdinalIgnoreCase) ||
                        property.EndsWith("Explanation", StringComparison.OrdinalIgnoreCase))) break;
                    if (Guid.TryParse(value, out var id)) Remove(kinds, id);
                    break;
            }
        }

        private void Remove(ReferenceKind kinds, Guid id)
        {
            foreach (var (kind, candidates) in _unreferenced)
                if ((kinds & kind) != 0) candidates.Remove(id);
        }

        internal void ReadEmoji(string? value)
        {
            if (value is null) return;
            var remaining = value.AsSpan();
            const string prefix = ":server:";
            while (true)
            {
                var index = remaining.IndexOf(prefix, StringComparison.Ordinal);
                if (index < 0) return;
                remaining = remaining[(index + prefix.Length)..];
                if (remaining.Length >= 33 && remaining[32] == ':' &&
                    Guid.TryParseExact(remaining[..32], "N", out var id)) _unreferenced[ReferenceKind.Emoji].Remove(id);
            }
        }
    }

    /// <summary>Skips referenced candidates without starving later rows behind a fixed limit.</summary>
    private static async Task<Guid[]> UnreferencedAsync(IQueryable<Guid> orderedCandidates,
        RetentionReferences references, ReferenceKind kind, CancellationToken ct)
    {
        if (!references.HasCandidates(kind)) return [];
        var result = new List<Guid>(BatchSize);
        await foreach (var id in orderedCandidates.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (references.Contains(kind, id)) continue;
            result.Add(id);
            if (result.Count == BatchSize) break;
        }
        return [.. result];
    }
}
