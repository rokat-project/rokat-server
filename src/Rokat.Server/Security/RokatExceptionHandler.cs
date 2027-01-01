using Microsoft.AspNetCore.Diagnostics;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Security;

/// <summary>Converts unhandled application failures into the stable Rokat problem-details contract.</summary>
public sealed class RokatExceptionHandler(ILogger<RokatExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception,
        CancellationToken cancellationToken)
    {
        if (exception is OperationCanceledException && httpContext.RequestAborted.IsCancellationRequested)
            return false;

        if (httpContext.Response.HasStarted)
        {
            SafeExceptionLogging.Write(httpContext, exception, logger);
            return false;
        }

        await ApiProblemResults.From(exception, httpContext).ExecuteAsync(httpContext);
        return true;
    }
}
