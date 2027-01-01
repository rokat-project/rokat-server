using System.Net;
using System.Net.Sockets;

namespace Rokat.Catalog.Catalog;

/// <summary>Pins outbound catalog connections to validated DNS answers, including after DNS changes.</summary>
internal static class CatalogPinnedHttpConnection
{
    internal static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, cancellationToken);
        if (context.InitialRequestMessage.RequestUri is not { Scheme: "https" } uri ||
            !ServerAddressPolicy.IsSupportedHost(uri)) throw new HttpRequestException("Invalid catalog address.");
        if (!ServerAddressPolicy.AreSupportedAddresses(addresses))
            throw new HttpRequestException("The catalog endpoint resolved to an unsupported address.");

        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException("The catalog endpoint could not be reached.");
    }
}
