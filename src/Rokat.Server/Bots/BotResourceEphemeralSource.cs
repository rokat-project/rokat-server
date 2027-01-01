using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Contracts;
using Rokat.Infrastructure.Bots;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Realtime;

namespace Rokat.Server.Bots;

/// <summary>Projects only public current presence and media state under a subscribed bot's freshly checked grant.</summary>
public sealed class BotResourceEphemeralSource(
    RokatDbContext database,
    ProfileActivityRegistry activity,
    BotEphemeralTypingState typing,
    ChannelPresenceService participants,
    IVoiceModerationStore voice,
    BotEphemeralSnapshotIdentities identities,
    TimeProvider clock) : IBotResourceEphemeralSource
{
    public long Epoch => identities.Epoch;

    public async Task<IReadOnlyList<BotResourceEventDto>> ReadAsync(BotPrincipal actor, Guid scopeId,
        IReadOnlySet<string> categories, CancellationToken ct)
    {
        var results = new List<BotResourceEventDto>();
        var now = clock.GetUtcNow();
        if (scopeId == Guid.Empty && categories.Contains("presence"))
        {
            var profiles = await database.Users.AsNoTracking().Where(x => !x.IsAnonymized &&
                                                                          (x.BotInstallationId != null ||
                                                                           database.ProfileCredentials.Any(c =>
                                                                               c.UserId == x.Id)))
                .OrderBy(x => x.Id).Take(100).ToArrayAsync(ct);
            var onlineBots = await BotPresenceQueries.ActiveProfileIds(database, now).ToArrayAsync(ct);
            var payload = profiles.Select(x => new
            {
                x.Id,
                x.DisplayName,
                Presence = x.IsBot
                    ? onlineBots.Contains(x.Id) ? PresenceStatus.Online : PresenceStatus.Offline
                    : activity.Resolve(x.Id, x.PresencePreference, x.LastSeenAt, now)
            }).ToArray();
            results.Add(identities.Event(actor.InstallationId, scopeId, "presence", payload, now));
        }

        if (scopeId == Guid.Empty || scopeId == actor.InstallationId) return results;

        if (categories.Contains("typing"))
            results.Add(identities.Event(actor.InstallationId, scopeId, "typing", typing.Read(scopeId), now));
        var type = await database.Channels.AsNoTracking().Where(x => x.Id == scopeId).Select(x => x.Type)
            .SingleOrDefaultAsync(ct);
        if (type == Domain.Channels.ChannelType.Voice &&
            (categories.Contains("voice") || categories.Contains("media")))
        {
            var snapshot = await voice.GetStateAsync(actor.ToSessionPrincipal(), null, scopeId, ct);
            var safe = new
            {
                ChannelId = scopeId,
                snapshot.State,
                snapshot.ActiveCount,
                snapshot.MaxParticipants,
                Participants = snapshot.Participants.Select(x => new
                {
                    x.UserId,
                    x.DisplayName,
                    x.Identity,
                    x.MicState,
                    x.IsDeafened,
                    ServerMuted = snapshot.Restrictions.Any(r =>
                        r.UserId == x.UserId &&
                        (r.DeniedSources & Domain.Media.MediaPublishSources.Microphone) != 0),
                    x.PublishedSources,
                    x.IsBot,
                    x.MediaAccessState
                }).ToArray()
            };
            if (categories.Contains("voice"))
                results.Add(identities.Event(actor.InstallationId, scopeId, "voice", safe, now));
            if (categories.Contains("media"))
                results.Add(identities.Event(actor.InstallationId, scopeId, "media", safe, now));
        }
        else if (categories.Contains("presence") && type is Domain.Channels.ChannelType.Text
                     or Domain.Channels.ChannelType.Forum or Domain.Channels.ChannelType.ForumPost)
        {
            // A member grant can include a forum without permission to read its history.
            // Omit that channel's presence while allowing other updates to be delivered.
            var snapshot = await participants.TryGetAsync(actor.UserId, scopeId, ct);
            if (snapshot is not null)
                results.Add(identities.Event(actor.InstallationId, scopeId, "presence", snapshot, now));
        }

        return results;
    }
}

/// <summary>Assigns stable snapshot identities and monotonic ephemeral revisions within a bounded in-memory cache.</summary>
public sealed class BotEphemeralSnapshotIdentities
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(Guid Installation, Guid Scope, string Category), Entry> _entries = [];
    private long _sequence;

    public long Epoch { get; } = CreateEpoch();

    public BotResourceEventDto Event<T>(Guid installation, Guid scope, string category, T value, DateTimeOffset now)
    {
        var payload = JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload));
        lock (_gate)
        {
            var key = (installation, scope, category);
            if (_entries.TryGetValue(key, out var old) && old.Hash.AsSpan().SequenceEqual(hash)) return old.Event;
            if (_entries.Count >= 8192)
                foreach (var oldest in _entries.OrderBy(x => x.Value.Event.OccurredAt).Take(1024).Select(x => x.Key)
                             .ToArray())
                    _entries.Remove(oldest);
            var result = new BotResourceEventDto(Guid.NewGuid(), scope, ++_sequence, category + ".Snapshot", _sequence,
                now, payload);
            _entries[key] = new Entry(hash, result);
            return result;
        }
    }

    private static long CreateEpoch()
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        RandomNumberGenerator.Fill(bytes);
        return BitConverter.ToInt64(bytes) & long.MaxValue;
    }

    private sealed record Entry(byte[] Hash, BotResourceEventDto Event);
}
