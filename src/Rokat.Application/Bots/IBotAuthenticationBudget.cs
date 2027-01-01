namespace Rokat.Application.Bots;

/// <summary>Bounds authenticated machine credential issuance across every session of one installation.</summary>
public interface IBotAuthenticationBudget
{
    void Require(Guid installationId);
}
