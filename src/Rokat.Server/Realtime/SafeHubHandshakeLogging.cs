using Microsoft.AspNetCore.SignalR;
using Rokat.Application.Security;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Realtime;

/// <summary>Logs unexpected connection-handshake failures without recording credentials or client data.</summary>
internal static class SafeHubHandshakeLogging
{
    public static void Write(ILogger logger, HubCallerContext context, string hubName, Exception exception)
    {
        if (exception is HubException or ConnectionSecurityException ||
            (context.ConnectionAborted.IsCancellationRequested &&
             exception is OperationCanceledException or IOException or ObjectDisposedException))
            return;

        SafeWorkerFailure.Write(logger, exception, hubName + ".OnConnectedAsync", LogLevel.Error,
            context.GetHttpContext()?.TraceIdentifier, "HandshakeFailure");
    }
}
