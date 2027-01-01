using Rokat.Infrastructure.Persistence;

namespace Rokat.Server.Diagnostics;

/// <summary>Reads all bootstrap projections from one snapshot and avoids a MariaDB implicit transaction for every extra projection.</summary>
public sealed class BootstrapReadSnapshotFilter(RokatDbContext database) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        await using var snapshot = await database.BeginReadSnapshotAsync(context.HttpContext.RequestAborted);
        var result = await next(context);
        await snapshot.CommitAsync(context.HttpContext.RequestAborted);
        return result;
    }
}
