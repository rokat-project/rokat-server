using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Catalog;

/// <summary>Delivers the committed first-setup event without delaying setup or exposing its contents.</summary>
internal sealed class ServerInstallationWorker(
    IServiceScopeFactory scopes, IHttpClientFactory clients, ILogger<ServerInstallationWorker> logger) : BackgroundService
{
    internal const string HttpClientName = "RokatInstallation";
    private static readonly TimeSpan IdleInterval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var schedule = new CatalogRetrySchedule();
        while (!stoppingToken.IsCancellationRequested)
        {
            var remaining = schedule.Due - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
            {
                try { await Task.Delay(remaining > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : remaining, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                continue;
            }
            var delay = IdleInterval;
            try
            {
                var result = await DeliverAsync(stoppingToken);
                if (result.Finished || result.Delivered || result.Rejected) return;
                if (result.Pending)
                {
                    var now = DateTimeOffset.UtcNow;
                    schedule.Failure(now, result.RetryAfter, Random.Shared.NextDouble());
                    delay = schedule.Due - now;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                SafeWorkerFailure.Write(logger, exception, "ServerInstallation",
                    failureCode: "InstallationDeliveryFailed");
                var now = DateTimeOffset.UtcNow;
                schedule.Failure(now, null, Random.Shared.NextDouble());
                delay = schedule.Due - now;
            }
            try { await Task.Delay(delay > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : delay, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    internal async Task<DeliveryResult> DeliverAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<RokatDbContext>();
        var entry = await database.ServerInstallationOutbox.SingleOrDefaultAsync(cancellationToken);
        if (entry is null) return new DeliveryResult(false, false, false, null);
        if (entry.Payload is null || entry.Rejected) return new DeliveryResult(false, false, false, null, true);

        using var client = clients.CreateClient(HttpClientName);
        using var content = new StringContent(entry.Payload, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, InstallationEndpoint.Url);
        request.Content = content;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        switch (response.StatusCode)
        {
            case HttpStatusCode.NoContent:
                entry.ConfirmDelivery();
                await database.SaveChangesAsync(cancellationToken);
                return new DeliveryResult(true, false, true, null);
            case HttpStatusCode.BadRequest or HttpStatusCode.Conflict or
                HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnsupportedMediaType:
                entry.Reject();
                await database.SaveChangesAsync(cancellationToken);
                logger.LogWarning("Installation event rejected. StatusCode={StatusCode}", (int)response.StatusCode);
                return new DeliveryResult(false, true, true, null);
            default:
                var retryAfter = CatalogRetrySchedule.RetryAfter(response, DateTimeOffset.UtcNow);
                return new DeliveryResult(false, false, true, retryAfter);
        }
    }

    internal sealed record DeliveryResult(bool Delivered, bool Rejected, bool Pending, TimeSpan? RetryAfter,
        bool Finished = false);
}
