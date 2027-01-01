namespace Rokat.Application.Network;

/// <summary>Validates a bounded, editable draft even when a public listing is not ready to submit.</summary>
public static class NetworkOptionsPolicy
{
    /// <summary>Evaluates possible public destinations without disclosing the owner's settings to members.</summary>
    public static PasswordRemovalVisibilityDto VisibilityWithoutPassword(bool enabled, bool recommendations,
        bool publication, Uri? publicAddress)
    {
        if (!enabled || !ServerAddressPolicy.IsValidHttpOrigin(publicAddress))
            return new PasswordRemovalVisibilityDto(false, false);
        return new PasswordRemovalVisibilityDto(recommendations, publication);
    }

    public static bool IsValid(NetworkOptionsDto? options) =>
        options is
        {
            QuotaBytes: > 0, Categories.Length: <= 256, Tags.Length: <= 512,
            Language.Length: <= 32, Description.Length: <= 1024
        } &&
        !options.Categories.Any(char.IsControl) && !options.Tags.Any(char.IsControl) &&
        !options.Language.Any(char.IsControl) && !options.Description.Any(char.IsControl);
}
