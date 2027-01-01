using Rokat.Application.Persistence;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Server.Diagnostics;

/// <summary>Shares a pooled database connection across endpoint authorization and lookups before binary results are streamed.</summary>
public sealed class RequestDatabaseConnectionFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var provider = http.RequestServices.GetRequiredService<IDatabaseProviderAdapter>();
        if (provider.Provider != DatabaseProvider.MariaDb)
            return await next(context);
        var database = http.RequestServices.GetRequiredService<RokatDbContext>();
        await using var connection = await DatabaseConnectionLease.OpenAsync(database, http.RequestAborted);
        return await next(context);
    }
}
