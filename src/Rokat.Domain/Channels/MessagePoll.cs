namespace Rokat.Domain.Channels;

/// <summary>Stores immutable poll settings and its irreversible closing state.</summary>
public sealed class MessagePoll
{
    private MessagePoll()
    {
    }

    private MessagePoll(Guid messageId, string question, bool multiple, bool anonymous, bool change, bool withdrawal,
        int visibility, DateTimeOffset? closesAt)
    {
        if (messageId == Guid.Empty)
            throw new ArgumentException("A poll message identity is required.", nameof(messageId));
        PollDefinition.ValidateQuestion(question);
        if (visibility is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(visibility));
        MessageId = messageId;
        Question = question;
        AllowsMultipleAnswers = multiple;
        IsAnonymous = anonymous;
        AllowsVoteChange = change;
        AllowsVoteWithdrawal = withdrawal;
        ResultsVisibility = visibility;
        ClosesAt = closesAt?.ToUniversalTime();
    }

    public Guid MessageId { get; private set; }
    public string Question { get; private set; } = string.Empty;
    public bool AllowsMultipleAnswers { get; private set; }
    public bool IsAnonymous { get; private set; }
    public bool AllowsVoteChange { get; private set; }
    public bool AllowsVoteWithdrawal { get; private set; }
    public int ResultsVisibility { get; private set; }
    public DateTimeOffset? ClosesAt { get; private set; }
    public DateTimeOffset? ClosedAt { get; private set; }
    public int? CloseReason { get; private set; }
    public Guid? ClosedByUserId { get; private set; }
    public long Version { get; private set; } = 1;

    public static MessagePoll Create(Guid messageId, PollDefinition definition, bool multiple, bool anonymous,
        bool change, bool withdrawal, int visibility, DateTimeOffset now)
    {
        return new MessagePoll(messageId, definition.Question, multiple, anonymous, change, withdrawal, visibility,
            definition.ResolveDeadline(now));
    }

    public bool IsClosedAt(DateTimeOffset at)
    {
        return ClosedAt.HasValue || ClosesAt <= at;
    }

    public bool CanViewResults(bool hasVote, DateTimeOffset at)
    {
        return IsClosedAt(at) || ResultsVisibility == 0 || ResultsVisibility == 1 && hasVote;
    }

    /// <summary>Checks and records one ballot using only its previous selection and this poll's answer identities.</summary>
    public bool CastVote(PollBallot ballot, IReadOnlyCollection<Guid> previous, IReadOnlyCollection<Guid> requested,
        IReadOnlyCollection<Guid> validOptions, long expectedVersion, DateTimeOffset now)
    {
        if (ballot.MessageId != MessageId)
            throw new ArgumentException("The ballot belongs to another poll.", nameof(ballot));
        if (IsClosedAt(now)) throw new ChannelRuleException(ChannelRuleFailure.PollClosed, "The poll has ended.");
        if (ballot.Version != expectedVersion)
            throw new ChannelRuleException(ChannelRuleFailure.Conflict,
                "The command or ballot changed since it was loaded.");
        if (requested.Count > 10 || requested.Any(x => x == Guid.Empty) ||
            requested.Distinct().Count() != requested.Count)
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage, "The ballot is invalid.");
        if (!AllowsMultipleAnswers && requested.Count > 1)
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage, "This poll accepts one answer.");
        if (requested.Any(x => !validOptions.Contains(x)))
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage,
                "An answer does not belong to this poll.");
        var changed = !previous.Order().SequenceEqual(requested.Order());
        if (requested.Count == 0 && !AllowsVoteWithdrawal)
            throw new ChannelRuleException(ChannelRuleFailure.Forbidden, "Vote withdrawal is disabled.");
        if (!changed) return false;
        if (previous.Count > 0 && requested.Count > 0 && !AllowsVoteChange)
            throw new ChannelRuleException(ChannelRuleFailure.Forbidden, "Vote changes are disabled.");
        ballot.RecordVote(requested.Count > 0);
        Version++;
        return true;
    }

    /// <summary>Records a manual close, preserving the historical deadline when it already elapsed.</summary>
    public void CloseBy(Guid actor, Guid author, bool moderator, DateTimeOffset at)
    {
        RequireClosingActor(actor, author, moderator);
        if (Expire(at)) return;
        Close(at, false, actor);
    }

    public static void RequireClosingActor(Guid actor, Guid author, bool moderator)
    {
        if (actor == Guid.Empty) throw new ArgumentException("The closing actor is required.", nameof(actor));
        if (actor != author && !moderator)
            throw new ChannelRuleException(ChannelRuleFailure.Forbidden,
                "Only the author or a poll moderator may close this poll.");
    }

    /// <summary>Closes a due poll at its configured deadline; observing it early has no effect.</summary>
    public bool Expire(DateTimeOffset at)
    {
        if (ClosedAt.HasValue || !ClosesAt.HasValue || ClosesAt > at) return false;
        Close(ClosesAt.Value, true, null);
        return true;
    }

    private void Close(DateTimeOffset at, bool deadline, Guid? actor)
    {
        if (ClosedAt.HasValue) return;
        ClosedAt = deadline ? ClosesAt ?? at : at.ToUniversalTime();
        CloseReason = deadline ? 1 : 0;
        ClosedByUserId = actor;
        Version++;
    }
}
