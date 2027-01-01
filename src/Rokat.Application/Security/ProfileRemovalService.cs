namespace Rokat.Application.Security;

public interface IProfileRemovalStore
{
    Task RemoveAsync(Guid instanceId, string selector, string verifier, CancellationToken cancellationToken = default);
}

/// <summary>Deletes only the profile proven by its persistent secret, also allowing disconnected users to leave a server.</summary>
public sealed class ProfileRemovalService(IProfileRemovalStore store)
{
    public Task RemoveAsync(Guid instanceId, string profileSecret, CancellationToken cancellationToken = default)
    {
        if (instanceId == Guid.Empty || string.IsNullOrWhiteSpace(profileSecret) || profileSecret.Length > 256)
            throw new InvalidProfileCredentialException();
        var parts = OpaqueCredential.Parse(profileSecret, "profile secret");
        return store.RemoveAsync(instanceId, parts.Selector, parts.Verifier, cancellationToken);
    }
}
