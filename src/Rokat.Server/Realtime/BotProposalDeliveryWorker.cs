using Microsoft.AspNetCore.SignalR;
using Rokat.Application.Channels;
using Rokat.Infrastructure.Persistence;
using Permission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Realtime;

/// <summary>Invalidates the pending bot request list for authorized live administrators.</summary>
public sealed class BotProposalDeliveryWorker(
    BotProposalSignal signal, IServiceScopeFactory scopes, ILogger<BotProposalDeliveryWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        long delivered = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            await signal.WaitAsync(delivered, stoppingToken);
            var revision = signal.Revision;
            try
            {
                await NotifyAsync(scopes, stoppingToken);
                delivered = revision;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Bot proposal notification failed; retrying.");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    internal static async Task NotifyAsync(IServiceScopeFactory scopes, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var audience = services.GetRequiredService<RealtimeAudienceService>();
        var authorization = services.GetRequiredService<IChannelAuthorizationStore>();
        var connections = services.GetRequiredService<ChannelSubscriptionRegistry>().GetRegisteredConnections();
        var hub = services.GetRequiredService<IHubContext<AppHub>>();
        const Permission required = Permission.OpenAdminPanel | Permission.ManageIntegrations;
        foreach (var batch in connections.Chunk(128))
        {
            var candidates = batch.Select(connection =>
                new RealtimeAudienceSession(connection.SessionId, connection.UserId)).ToArray();
            var admission = await audience.CheckAsync(candidates, [], ct);
            if (admission.UsableSessions.Count == 0) continue;
            var permissions = await authorization.GetEffectiveBatchAsync(
                (Guid[])[.. admission.UsableSessions.Select(session => session.UserId).Distinct()], [], ct);
            var recipients = batch.Where(connection =>
                    admission.UsableSessions.Contains(new RealtimeAudienceSession(connection.SessionId, connection.UserId)) &&
                    (permissions.GetServerPermissions(connection.UserId) & required) == required)
                .Select(connection => connection.ConnectionId).ToArray();
            if (recipients.Length > 0) await hub.Clients.Clients(recipients).SendAsync("BotProposalsChanged", ct);
        }
    }
}
