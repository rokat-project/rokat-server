namespace Rokat.Domain.Channels;

/// <summary>Owns the validated immutable question, distinct answers and deadline of a new poll.</summary>
public sealed class PollDefinition
{
    private PollDefinition(string question, string[] options, int? durationSeconds, DateTimeOffset? closesAt)
    {
        Question = question;
        Options = Array.AsReadOnly(options);
        DurationSeconds = durationSeconds;
        ClosesAt = closesAt?.ToUniversalTime();
    }

    public string Question { get; }
    public IReadOnlyList<string> Options { get; }
    public int? DurationSeconds { get; }
    public DateTimeOffset? ClosesAt { get; }

    public static PollDefinition Create(string? question, IEnumerable<string>? options, int visibility,
        int? durationSeconds, DateTimeOffset? closesAt)
    {
        question = question?.Trim() ?? string.Empty;
        var answers = options?.Select(x => x?.Trim() ?? string.Empty).ToArray() ?? [];
        ValidateQuestion(question);
        if (answers.Length is < 2 or > 10 ||
            answers.Any(x => string.IsNullOrWhiteSpace(x) || x.EnumerateRunes().Count() > 100) ||
            answers.Distinct(StringComparer.OrdinalIgnoreCase).Count() != answers.Length ||
            visibility is < 0 or > 2 || durationSeconds is <= 0 ||
            (durationSeconds.HasValue && closesAt.HasValue))
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage,
                "Polls require a question of at most 500 characters and two to ten distinct answers of at most 100 characters.");
        return new PollDefinition(question, answers, durationSeconds, closesAt);
    }

    public DateTimeOffset? ResolveDeadline(DateTimeOffset now)
    {
        DateTimeOffset? deadline;
        try
        {
            deadline = DurationSeconds.HasValue ? now.AddSeconds(DurationSeconds.Value) : ClosesAt;
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage, "The poll deadline is invalid.");
        }

        return deadline <= now
            ? throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage, "The deadline must be in the future.")
            : deadline?.ToUniversalTime();
    }

    internal static void ValidateQuestion(string question)
    {
        if (string.IsNullOrWhiteSpace(question) || question.EnumerateRunes().Count() > 500)
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage,
                "A poll requires a question of at most 500 characters.");
    }
}
