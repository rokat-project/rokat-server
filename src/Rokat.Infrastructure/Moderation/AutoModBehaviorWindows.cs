using Rokat.Domain.Moderation;

namespace Rokat.Infrastructure.Moderation;

/// <summary>Keeps bounded per-profile publication windows and deduplicates retries without retaining message text.</summary>
public sealed class AutoModBehaviorWindows
{
    private readonly int _maximumProfiles;
    private readonly int _maximumAttempts;
    private readonly int _maximumMentions;

    public AutoModBehaviorWindows(int maximumProfiles = 10000, int maximumAttempts = 100000,
        int maximumMentions = 500000)
    {
        if (maximumProfiles < 1 || maximumAttempts < 1 || maximumMentions < 1)
            throw new ArgumentOutOfRangeException(nameof(maximumProfiles));
        _maximumProfiles = maximumProfiles;
        _maximumAttempts = maximumAttempts;
        _maximumMentions = maximumMentions;
    }

    public static AutoModBehaviorWindows Shared { get; } = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<(Guid Profile, Guid Rule), List<Attempt>> _profiles = [];
    private int _attemptCount;
    private int _mentionCount;

    private sealed record Attempt(
        Guid RequestId,
        Guid ScopeId,
        string Fingerprint,
        DateTimeOffset At,
        string[] Mentions);

    public AutoModAttemptFacts Observe(Guid profileId, Guid requestId, Guid scopeId, string fingerprint,
        string[] mentions, DateTimeOffset now, bool editing, AutoModSpamOptions? spam,
        AutoModMentionOptions? mentionOptions, Guid ruleId = default)
    {
        lock (_gate)
        {
            foreach (var (key, attemptsForProfile) in _profiles)
            {
                if (attemptsForProfile.Count != 0 && attemptsForProfile[^1].At >= now.AddHours(-1)) continue;
                _attemptCount -= attemptsForProfile.Count;
                _mentionCount -= attemptsForProfile.Sum(a => a.Mentions.Length);
                _profiles.Remove(key);
            }

            if (!_profiles.TryGetValue((profileId, ruleId), out var attempts))
            {
                if (_profiles.Count >= _maximumProfiles)
                    throw new InvalidOperationException("The moderation window capacity was reached.");
                _profiles[(profileId, ruleId)] = attempts = [];
            }

            var expired = attempts.Where(a => a.At < now.AddHours(-1)).ToArray();
            attempts.RemoveAll(a => a.At < now.AddHours(-1));
            _attemptCount -= expired.Length;
            _mentionCount -= expired.Sum(a => a.Mentions.Length);
            if (!editing && attempts.All(a => a.RequestId != requestId))
            {
                if (attempts.Count >= 4096 || _attemptCount >= _maximumAttempts ||
                    _mentionCount + mentions.Length > _maximumMentions)
                    throw new InvalidOperationException("The moderation profile capacity was reached.");
                attempts.Add(new Attempt(requestId, scopeId, fingerprint, now, mentions));
                _attemptCount++;
                _mentionCount += mentions.Length;
            }

            var o = spam ?? new AutoModSpamOptions();
            var m = mentionOptions ?? new AutoModMentionOptions();
            var repeated = string.IsNullOrEmpty(fingerprint)
                ? 0
                : attempts.Count(a =>
                    a.ScopeId == scopeId && a.Fingerprint == fingerprint &&
                    a.At >= now.AddSeconds(-o.RepeatedTextWindowSeconds));
            var frequency =
                attempts.Count(a => a.ScopeId == scopeId && a.At >= now.AddSeconds(-o.FrequencyWindowSeconds));
            var scopes = string.IsNullOrEmpty(fingerprint)
                ? 0
                : attempts.Where(a =>
                        a.Fingerprint == fingerprint && a.At >= now.AddSeconds(-o.CrossChannelWindowSeconds))
                    .Select(a => a.ScopeId).Distinct().Count();
            var series = attempts.Where(a => a.At >= now.AddSeconds(-m.SeriesWindowSeconds))
                .SelectMany(a => a.Mentions).Concat(mentions).Distinct(StringComparer.Ordinal).Count();
            // Edits do not create publication attempts and do not trigger historical text/frequency signals.
            return new AutoModAttemptFacts(editing ? 0 : repeated, editing ? 0 : frequency, editing ? 0 : scopes,
                series);
        }
    }
}
