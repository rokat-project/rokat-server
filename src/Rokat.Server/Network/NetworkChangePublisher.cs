using Microsoft.AspNetCore.SignalR;
using Rokat.Application.Operations;
using Rokat.Infrastructure.Operations;
using Rokat.Application.Media;
using Rokat.Server.Realtime;
using Rokat.Server.Security;

namespace Rokat.Server.Network;

/// <summary>Refreshes active clients and wakes publication only after a successful policy commit.</summary>
internal sealed class NetworkChangePublisher(ServerInfoService info, MediaOptions media,
    IHubContext<AppHub, IAppClient> hub, ServerSetupTiming publication)
{
    public async Task NotifyAsync(CancellationToken token, bool publicationChanged = true)
    {
        if (publicationChanged) publication.Complete();
        var current = await info.GetAsync(token);
        await hub.Clients.All.ServerInfoChanged(PublicServerInfo.Create(current, media.Enabled));
    }
}
