using Rokat.Domain.Channels;

namespace Rokat.Application.Channels;

/// <summary>Translates channel domain rejections into the application's established error vocabulary.</summary>
public static class ChannelRuleErrors
{
    public static T Apply<T>(Func<T> decision)
    {
        try
        {
            return decision();
        }
        catch (ChannelRuleException exception)
        {
            throw ToApplicationException(exception);
        }
    }

    public static void Apply(Action decision)
    {
        try
        {
            decision();
        }
        catch (ChannelRuleException exception)
        {
            throw ToApplicationException(exception);
        }
    }

    public static TextChannelException ToApplicationException(ChannelRuleException exception)
    {
        return new TextChannelException(
            exception.Failure switch
            {
                ChannelRuleFailure.InvalidMessage => "MessageInvalid",
                ChannelRuleFailure.InvalidRequest => "InvalidRequest",
                ChannelRuleFailure.Forbidden => "Forbidden",
                ChannelRuleFailure.Conflict => "Conflict",
                ChannelRuleFailure.PollClosed => "PollClosed",
                ChannelRuleFailure.PinLimitReached => "PinLimitReached",
                ChannelRuleFailure.ArchivedChannel => "ArchivedChannel",
                ChannelRuleFailure.InvalidChannelType => "ChannelTypeInvalid",
                ChannelRuleFailure.FileCountExceeded => "FileCountExceeded",
                _ => throw new ArgumentOutOfRangeException(nameof(exception))
            }, exception.Message, exception);
    }
}
