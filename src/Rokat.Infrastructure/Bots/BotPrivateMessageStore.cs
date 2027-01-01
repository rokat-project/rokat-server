using Rokat.Domain.Bots;

namespace Rokat.Infrastructure.Bots;

/// <summary>Retains bounded private message bodies and attachment capabilities only in process memory.</summary>
public sealed class BotPrivateMessageStore
{
    public static BotPrivateMessageStore Shared { get; } = new();
    private readonly Lock _gate = new();
    private DateTimeOffset _observedAt;

    // Call under _gate. A clock correction must not make an expired private value readable again.
    private DateTimeOffset Observe(DateTimeOffset now)
    {
        if (now > _observedAt) _observedAt = now;
        return _observedAt;
    }

    private readonly Dictionary<Guid, Entry> _messages = [];

    private readonly
        Dictionary<(Guid Id, long Version), (BotInteractionPresentationRequest Value, DateTimeOffset ExpiresAt)>
        _presentations = [];

    private readonly Dictionary<Guid, (BotInteractionInputDto Value, DateTimeOffset ExpiresAt)> _inputs = [];
    private readonly Dictionary<Guid, (BotInvocationContextDto Context, DateTimeOffset ExpiresAt)> _contexts = [];
    private readonly Dictionary<Guid, (ProgressValue Current, ProgressValue? Previous)> _progress = [];

    private sealed record ProgressValue(long Version, BotInteractionProgressDto Value, DateTimeOffset ExpiresAt);

    private readonly Dictionary<Guid, (string Data, IReadOnlyList<string> Values, DateTimeOffset ExpiresAt)>
        _callbacks = [];

    private readonly Dictionary<(Guid Actor, Guid Request), (BotMessageDto Message, DateTimeOffset ExpiresAt)>
        _receipts = [];

    public SemaphoreSlim Mutation { get; } = new(1, 1);
    private const int MaximumMessages = 4096;

    public sealed record Entry(
        BotInteractionResult Result,
        IReadOnlyList<BotResultAttachment> Attachments,
        DateTimeOffset ExpiresAt);

    public Entry? Find(Guid id, DateTimeOffset now)
    {
        lock (_gate)
        {
            now = Observe(now);
            return _messages.TryGetValue(id, out var entry) && entry.ExpiresAt > now
                ? entry with { Result = entry.Result.Snapshot() }
                : null;
        }
    }

    public IReadOnlyList<Entry> ForInteraction(Guid id, DateTimeOffset now)
    {
        lock (_gate)
        {
            now = Observe(now);
            return (Entry[])[.. _messages.Values.Where(x => x.ExpiresAt > now && x.Result.InteractionId == id)
                .OrderBy(x => x.Result.CreatedAt).ThenBy(x => x.Result.Id)
                .Select(x => x with { Result = x.Result.Snapshot() })];
        }
    }

    public void RequireCapacity(DateTimeOffset now)
    {
        lock (_gate)
        {
            now = Observe(now);
            RemoveExpired(_messages, now, static entry => entry.ExpiresAt);
            if (_messages.Count >= MaximumMessages)
                throw new BotRuleException("RateLimited", "The temporary message buffer is full.");
        }
    }

    public void Put(BotInteractionResult result, IReadOnlyList<BotResultAttachment> attachments,
        DateTimeOffset expiresAt)
    {
        if (result.IsPublic) throw new InvalidOperationException("Public messages belong in channel history.");
        lock (_gate)
        {
            _messages[result.Id] = new Entry(result.Snapshot(), (BotResultAttachment[])[.. attachments], expiresAt);
        }
    }

    public Guid[] ReferencedFiles(DateTimeOffset now)
    {
        lock (_gate)
        {
            now = Observe(now);
            return [.. _messages.Values.Where(x => x.ExpiresAt > now && !x.Result.Deleted).SelectMany(x => x.Attachments)
                .Select(x => x.FileId).Distinct()];
        }
    }

    public void RequireReceiptCapacity(DateTimeOffset now)
    {
        lock (_gate)
        {
            now = Observe(now);
            RemoveExpired(_receipts, now, static entry => entry.ExpiresAt);
            if (_receipts.Count >= 16384)
                throw new BotRuleException("RateLimited", "The temporary receipt buffer is full.");
        }
    }

    public void PutReceipt(Guid actor, Guid request, BotMessageDto message, DateTimeOffset expiresAt)
    {
        lock (_gate)
        {
            _receipts[(actor, request)] = (message, expiresAt);
        }
    }

    public BotMessageDto? Receipt(Guid actor, Guid request, DateTimeOffset now)
    {
        lock (_gate)
        {
            now = Observe(now);
            return _receipts.TryGetValue((actor, request), out var receipt) && receipt.ExpiresAt > now ? receipt.Message : null;
        }
    }

    /// <summary>Commits or rolls back one bounded volatile reservation alongside its authoritative SQL transaction.</summary>
    public sealed class Publication(Action<bool> finish) : IDisposable
    {
        private Action<bool>? _finish = finish;

        public void Publish()
        {
            Interlocked.Exchange(ref _finish, null)?.Invoke(true);
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _finish, null)?.Invoke(false);
        }
    }

    public Publication ReserveContext(Guid id, BotInvocationContextDto context, DateTimeOffset expiresAt,
        DateTimeOffset now)
    {
        lock (_gate)
        {
            now = Observe(now);
            RemoveExpired(_contexts, now, static entry => entry.ExpiresAt);
            if (_contexts.ContainsKey(id))
                throw new InvalidOperationException("Context reservations require a fresh interaction identity.");
            if (_contexts.Count >= MaximumMessages)
                throw new BotRuleException("RateLimited", "The temporary context buffer is full.");
            // A new interaction ID has no visible SQL row until commit. Every API reader first loads that row,
            // so reserving its context now closes the post-commit hydration gap without exposing uncommitted input.
            _contexts.Add(id, (context, expiresAt));
            return new Publication(publish =>
            {
                if (publish) return;
                lock (_gate)
                {
                    _contexts.Remove(id);
                }
            });
        }
    }

    public BotInvocationContextDto? Context(Guid id, DateTimeOffset now)
    {
        lock (_gate)
        {
            now = Observe(now);
            return _contexts.TryGetValue(id, out var entry) && entry.ExpiresAt > now ? entry.Context : null;
        }
    }

    /// <summary>Stages progress for readers of the matching SQL version, including during commit notification.</summary>
    public Publication ReserveProgress(Guid id, long version, BotInteractionProgressDto progress,
        DateTimeOffset expiresAt, DateTimeOffset now)
    {
        lock (_gate)
        {
            now = Observe(now);
            RemoveExpired(_progress, now, static entry => entry.Current.ExpiresAt);
            var previous = _progress.GetValueOrDefault(id).Current;
            if (previous is null && _progress.Count >= MaximumMessages)
                throw new BotRuleException("RateLimited", "The temporary progress buffer is full.");
            if (previous?.Version >= version)
                throw new BotRuleException("Conflict", "The operation changed; read its current state.");
            // SQL serializes writers for this interaction. Until commit, readers still see the previous version.
            var current = new ProgressValue(version, progress, expiresAt);
            _progress[id] = (current, previous);
            return new Publication(publish =>
            {
                lock (_gate)
                {
                    // A second transaction can commit before the first continuation resumes.
                    if (!ReferenceEquals(_progress.GetValueOrDefault(id).Current, current)) return;
                    if (publish) _progress[id] = (current, null);
                    else if (previous is not null) _progress[id] = (previous, null);
                    else _progress.Remove(id);
                }
            });
        }
    }

    public BotInteractionProgressDto? Progress(Guid id, long version, DateTimeOffset now)
    {
        lock (_gate)
        {
            now = Observe(now);
            if (!_progress.TryGetValue(id, out var entry) || entry.Current.ExpiresAt <= now) return null;
            if (entry.Current.Version <= version) return entry.Current.Value;
            return entry.Previous?.Version <= version && entry.Previous.ExpiresAt > now ? entry.Previous.Value : null;
        }
    }

    public Publication ReservePresentation(Guid id, long version, BotInteractionPresentationRequest value,
        DateTimeOffset expiresAt, DateTimeOffset now)
    {
        lock (_gate)
        {
            now = Observe(now);
            RemoveExpired(_presentations, now, static entry => entry.ExpiresAt);
            if (_presentations.Count >= MaximumMessages)
                throw new BotRuleException("RateLimited", "The temporary form buffer is full.");
            var key = (id, version);
            if (!_presentations.TryAdd(key, (value, expiresAt)))
                throw new InvalidOperationException("A presentation version already exists.");
            return new Publication(publish =>
            {
                if (publish) return;
                lock (_gate)
                {
                    _presentations.Remove(key);
                }
            });
        }
    }

    public BotInteractionPresentationRequest? Presentation(Guid id, long version, DateTimeOffset now)
    {
        lock (_gate)
        {
            now = Observe(now);
            return _presentations.TryGetValue((id, version), out var row) && row.ExpiresAt > now ? row.Value : null;
        }
    }

    public Publication ReserveInput(Guid id, BotInteractionInputDto value, DateTimeOffset expiresAt, DateTimeOffset now)
    {
        lock (_gate)
        {
            now = Observe(now);
            RemoveExpired(_inputs, now, static entry => entry.ExpiresAt);
            if (_inputs.Count >= MaximumMessages)
                throw new BotRuleException("RateLimited", "The temporary input buffer is full.");
            if (!_inputs.TryAdd(id, (value, expiresAt)))
                throw new InvalidOperationException("An input identity already exists.");
            return new Publication(publish =>
            {
                if (publish) return;
                lock (_gate)
                {
                    _inputs.Remove(id);
                }
            });
        }
    }

    public BotInteractionInputDto? Input(Guid id, DateTimeOffset now)
    {
        lock (_gate)
        {
            now = Observe(now);
            return _inputs.TryGetValue(id, out var row) && row.ExpiresAt > now ? row.Value : null;
        }
    }

    public void Purge(DateTimeOffset now)
    {
        lock (_gate)
        {
            now = Observe(now);
            Prune(now);
        }
    }

    public Publication ReserveCallback(Guid id, string data, IReadOnlyList<string> values, DateTimeOffset expiresAt,
        DateTimeOffset now)
    {
        lock (_gate)
        {
            now = Observe(now);
            RemoveExpired(_callbacks, now, static entry => entry.ExpiresAt);
            if (_callbacks.Count >= MaximumMessages)
                throw new BotRuleException("RateLimited", "The temporary callback buffer is full.");
            if (!_callbacks.TryAdd(id, (data, (string[])[.. values], expiresAt)))
                throw new InvalidOperationException("A callback identity already exists.");
            return new Publication(publish =>
            {
                if (publish) return;
                lock (_gate)
                {
                    _callbacks.Remove(id);
                }
            });
        }
    }

    public (string? Data, IReadOnlyList<string>? Values) Callback(Guid id, DateTimeOffset now)
    {
        lock (_gate)
        {
            now = Observe(now);
            return _callbacks.TryGetValue(id, out var callback) && callback.ExpiresAt > now ? (callback.Data, callback.Values) : (null, null);
        }
    }

    private void Prune(DateTimeOffset now)
    {
        RemoveExpired(_presentations, now, static entry => entry.ExpiresAt);
        RemoveExpired(_inputs, now, static entry => entry.ExpiresAt);
        RemoveExpired(_contexts, now, static entry => entry.ExpiresAt);
        RemoveExpired(_progress, now, static entry => entry.Current.ExpiresAt);
        RemoveExpired(_receipts, now, static entry => entry.ExpiresAt);
        RemoveExpired(_callbacks, now, static entry => entry.ExpiresAt);
        RemoveExpired(_messages, now, static entry => entry.ExpiresAt);
    }

    private static void RemoveExpired<TKey, TValue>(Dictionary<TKey, TValue> entries, DateTimeOffset now,
        Func<TValue, DateTimeOffset> expiresAt) where TKey : notnull
    {
        foreach (var key in entries.Where(entry => expiresAt(entry.Value) <= now).Select(entry => entry.Key).ToArray())
            entries.Remove(key);
    }
}
