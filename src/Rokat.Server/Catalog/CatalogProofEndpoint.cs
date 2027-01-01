namespace Rokat.Server.Catalog;

/// <summary>Checks the challenge before reading the lightweight setup-completion flag.</summary>
internal static class CatalogProofEndpoint
{
    internal static async Task<string?> CreateAsync(CatalogPublicationStateStore state, string origin,
        string? challenge, Func<CancellationToken, Task<bool>> isSetupComplete, CancellationToken cancellationToken)
    {
        if (!state.TryCreateProof(origin, challenge, out var proof)) return null;
        return await isSetupComplete(cancellationToken) ? proof : null;
    }
}
