using System.Diagnostics;
using System.Net;

namespace Rokat.Sfu.Hosting;

/// <summary>Reports process resource metrics to the Rokat server over the private loopback listener.</summary>
internal static class SfuProcessMetrics
{
    public static IResult Read(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is null || !IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address))
            return Results.NotFound();

        using var process = Process.GetCurrentProcess();
        var startedAt = new DateTimeOffset(process.StartTime).ToUnixTimeMilliseconds() / 1000d;
        return Results.Text(FormattableString.Invariant(
            $"process_cpu_seconds_total {process.TotalProcessorTime.TotalSeconds:R}\nprocess_start_time_seconds {startedAt:R}\nprocess_resident_memory_bytes {process.WorkingSet64}\n"),
            "text/plain; version=0.0.4");
    }
}
