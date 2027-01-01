namespace Rokat.Infrastructure.Persistence;

/// <summary>Retains bounded process-local revisions of committed public presence changes for recoverable workers.</summary>
public sealed class PresenceChangeJournal(
    TextEventOutboxSignal? textEvents = null,
    Rokat.Application.Bots.BotUpdateSignal? botUpdates = null,
    BotProposalSignal? botProposals = null)
{
    public const int MaximumDirtyIds = 1024;
    private readonly Lock _gate = new();
    private readonly Lock _voiceSignalGate = new();
    private readonly SemaphoreSlim _voicePending = new(0, 1);
    private readonly RevisionSet _profiles = new();
    private readonly RevisionSet _voice = new();

    public PresenceChangeSnapshot CaptureProfiles(long afterRevision)
    {
        lock (_gate)
        {
            return _profiles.Capture(afterRevision);
        }
    }

    public PresenceChangeSnapshot CaptureVoice(long afterRevision)
    {
        lock (_gate)
        {
            return _voice.Capture(afterRevision);
        }
    }

    /// <summary>Invalidates one profile projection after an in-memory activity-state transition.</summary>
    public void NotifyProfileActivity(Guid userId)
    {
        lock (_gate)
        {
            _profiles.Commit(userId);
        }
    }

    internal void Commit(PresenceChangeSet changes)
    {
        lock (_gate)
        {
            _profiles.Commit(changes.ProfileIds, changes.AllProfiles);
            _voice.Commit(changes.ChannelIds, changes.AllVoice);
        }

        if (changes.HasTextEvents) textEvents?.Notify();
        if (changes.HasBotUpdates) botUpdates?.Notify();
        if (changes.HasBotProposals) botProposals?.Notify();
        if (!changes.HasVoiceChanges) return;

        lock (_voiceSignalGate)
            if (_voicePending.CurrentCount == 0)
                _voicePending.Release();
    }

    /// <summary>Wakes the voice publisher after committed changes while bounding missed wakeups to one.</summary>
    public Task<bool> WaitForVoiceChangeAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
        _voicePending.WaitAsync(timeout, cancellationToken);

    /// <summary>Collapses overflow into a full invalidation without retaining an unbounded history of identities.</summary>
    private sealed class RevisionSet
    {
        private readonly Dictionary<Guid, long> _dirty = [];
        private long _revision;
        private long _fullRevision;

        public void Commit(Guid id)
        {
            if (BeginRevision(1, false)) _dirty[id] = _revision;
        }

        public void Commit(HashSet<Guid> ids, bool all)
        {
            if (!BeginRevision(ids.Count, all)) return;
            foreach (var id in ids) _dirty[id] = _revision;
        }

        private bool BeginRevision(int count, bool all)
        {
            if (!all && count == 0) return false;
            _revision = checked(_revision + 1);
            if (!all && _dirty.Count + count <= MaximumDirtyIds) return true;

            _dirty.Clear();
            _fullRevision = _revision;
            return false;
        }

        public PresenceChangeSnapshot Capture(long afterRevision)
        {
            return new PresenceChangeSnapshot(_revision, afterRevision < _fullRevision,
                afterRevision >= _revision || afterRevision < _fullRevision
                    ? []
                    : _dirty.Where(pair => pair.Value > afterRevision).Select(pair => pair.Key).ToArray());
        }
    }
}

public sealed record PresenceChangeSnapshot(long Revision, bool FullRefresh, IReadOnlyList<Guid> DirtyIds);

/// <summary>Accumulates bounded identities within a save or explicit transaction before exposing its commit.</summary>
internal sealed class PresenceChangeSet
{
    public HashSet<Guid> ProfileIds { get; } = [];
    public HashSet<Guid> ChannelIds { get; } = [];
    public bool AllProfiles { get; private set; }
    public bool AllVoice { get; private set; }
    public bool HasTextEvents { get; private set; }
    public bool HasBotUpdates { get; private set; }
    public bool HasBotProposals { get; private set; }
    public bool HasVoiceChanges => AllVoice || ChannelIds.Count > 0;

    public void BotUpdates()
    {
        HasBotUpdates = true;
    }

    public void BotProposals() => HasBotProposals = true;

    public void TextEvents()
    {
        HasTextEvents = true;
    }

    public void Profile(Guid id)
    {
        if (AllProfiles) return;
        ProfileIds.Add(id);
        if (ProfileIds.Count > PresenceChangeJournal.MaximumDirtyIds) Profiles();
    }

    public void Channel(Guid id)
    {
        if (AllVoice) return;
        ChannelIds.Add(id);
        if (ChannelIds.Count > PresenceChangeJournal.MaximumDirtyIds) Voice();
    }

    public void Profiles()
    {
        AllProfiles = true;
        ProfileIds.Clear();
    }

    public void Voice()
    {
        AllVoice = true;
        ChannelIds.Clear();
    }

    public void Merge(PresenceChangeSet other)
    {
        HasTextEvents |= other.HasTextEvents;
        HasBotUpdates |= other.HasBotUpdates;
        HasBotProposals |= other.HasBotProposals;
        if (other.AllProfiles) Profiles();
        else
            foreach (var id in other.ProfileIds)
                Profile(id);
        if (other.AllVoice) Voice();
        else
            foreach (var id in other.ChannelIds)
                Channel(id);
    }
}
