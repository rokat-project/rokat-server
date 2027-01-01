using Rokat.Application.Security;

namespace Rokat.Application.Operations;

/// <summary>Requires the separate administrative session before reading or publishing server appearance.</summary>
public sealed class ServerAppearanceService(AdministrationService administration, IServerAppearanceStore store)
{
    public async Task<ServerCoverSourceDto?> ReadCoverSourceAsync(string token,
        CancellationToken cancellationToken = default)
    {
        await administration.AuthenticateSectionAsync(token, "appearance", cancellationToken: cancellationToken);
        return await store.ReadCoverSourceAsync(cancellationToken);
    }

    public async Task<ServerBannerSourceDto?> ReadBannerSourceAsync(string token,
        CancellationToken cancellationToken = default)
    {
        await administration.AuthenticateSectionAsync(token, "appearance", cancellationToken: cancellationToken);
        return await store.ReadBannerSourceAsync(cancellationToken);
    }

    public async Task<ServerAppearanceRecord> ReadForAdministratorAsync(string token,
        CancellationToken cancellationToken = default)
    {
        await administration.AuthenticateSectionAsync(token, "appearance", cancellationToken: cancellationToken);
        return await store.ReadAsync(cancellationToken);
    }

    public async Task<ServerAppearanceRecord> PublishAsync(string token, PublishServerAppearanceCommand command,
        CancellationToken cancellationToken = default)
    {
        var administrator = await administration.AuthenticateSectionAsync(token, "appearance", cancellationToken: cancellationToken);
        ArgumentNullException.ThrowIfNull(command);
        if (command.RequestId == Guid.Empty) throw new ArgumentException("RequestId is required.", nameof(command));
        if (command.ExpectedVersion <= 0)
            throw new ArgumentOutOfRangeException(nameof(command), "A positive publication version is required.");
        return await store.PublishAsync(administrator.SessionId, command, cancellationToken);
    }
}
