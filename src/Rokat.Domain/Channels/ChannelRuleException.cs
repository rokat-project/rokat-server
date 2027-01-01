namespace Rokat.Domain.Channels;

public enum ChannelRuleFailure
{
    InvalidMessage,
    InvalidRequest,
    Forbidden,
    Conflict,
    PollClosed,
    PinLimitReached,
    ArchivedChannel,
    InvalidChannelType,
    FileCountExceeded
}

/// <summary>Reports a rejected channel decision independently of its transport and persistence adapter.</summary>
public sealed class ChannelRuleException(ChannelRuleFailure failure, string message) : Exception(message)
{
    public ChannelRuleFailure Failure { get; } = failure;
}
