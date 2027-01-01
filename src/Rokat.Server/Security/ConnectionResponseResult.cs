namespace Rokat.Server.Security;

/// <summary>Finishes credential delivery before retiring an interrupted connection attempt.</summary>
internal sealed class ConnectionResponseResult(
    IResult response,
    ConnectionAttemptRegistry registry,
    ConnectionAttemptRegistry.Attempt attempt) : IResult
{
    public async Task ExecuteAsync(HttpContext context)
    {
        try
        {
            context.RequestAborted.ThrowIfCancellationRequested();
            attempt.Cancellation.Token.ThrowIfCancellationRequested();
            await response.ExecuteAsync(context);
            await context.Response.CompleteAsync();
            context.RequestAborted.ThrowIfCancellationRequested();
            attempt.Cancellation.Token.ThrowIfCancellationRequested();
        }
        catch
        {
            await registry.CleanupAsync(attempt);
            throw;
        }
    }
}
