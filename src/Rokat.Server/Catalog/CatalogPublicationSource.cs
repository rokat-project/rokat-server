using Microsoft.EntityFrameworkCore;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Configuration;

namespace Rokat.Server.Catalog;

/// <summary>Reads a consistent publication decision without exposing credentials or accessing other servers.</summary>
internal interface ICatalogPublicationSource
{
    Task<CatalogPublicationOptions?> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>Resolves the creator's choice and current access mode again for each public operation.</summary>
internal sealed class CatalogPublicationSource(IServiceScopeFactory scopes, CatalogDestinationOptions destination)
    : ICatalogPublicationSource
{
    public async Task<CatalogPublicationOptions?> ReadAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RokatDbContext>();
        var url = destination.Url;
        return await (from server in db.ServerSettings.AsNoTracking()
                      join network in db.NetworkSettings.AsNoTracking() on server.Id equals network.Id
                      where server.Id == 1 && server.SetupCompleted
                      select new CatalogPublicationOptions
                      {
                          Url = url,
                          Enabled = network.Enabled && network.Publication,
                          PasswordRequired = server.ServerPasswordHash != null || server.BootstrapPasswordHash != null,
                          Categories = network.Categories,
                          Tags = network.Tags,
                          Language = network.Language,
                          Description = network.Description
                      }).SingleOrDefaultAsync(cancellationToken);
    }
}
