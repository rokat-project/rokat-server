using Rokat.Server.Security;

namespace Rokat.Server.Files;

/// <summary>Maps file operation failures before result execution, preserving cancellation and streamed responses.</summary>
public sealed class FileApiExceptionFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ApiProblemResults.From(FileEndpointSupport.MapException(exception), context.HttpContext);
        }
    }
}
