using Rokat.Application.Bots;
using Rokat.Application.Channels;
using Rokat.Server.Security;

namespace Rokat.Server.Bots;

/// <summary>Applies the existing profile write budget to verified machine authentication requests.</summary>
public sealed class BotAuthenticationBudget(ApiProtection protection) : IBotAuthenticationBudget
{
    public void Require(Guid installationId)
    {
        if (!protection.TryConsume("bot.credentials", installationId.ToString("D"), 120, 20))
            throw new TextChannelException("RateLimited", "The installation authentication budget is exhausted.");
    }
}
