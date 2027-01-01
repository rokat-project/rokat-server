namespace Rokat.Server.Hosting;

/// <summary>Keeps a newly switched installation closed to clients until the host finishes both health checks.</summary>
internal sealed class StartupMaintenanceGate(string dataDirectory)
{
    private readonly string _marker = Path.Combine(Path.GetFullPath(dataDirectory), ".rokat-maintenance");
    private volatile bool _opened;

    internal bool IsClosed
    {
        get
        {
            if (_opened) return false;
            try
            {
                _ = File.GetAttributes(_marker);
                return true;
            }
            catch (FileNotFoundException)
            {
                // Inaccessible storage must fail closed. Only an absent marker opens this process.
                _opened = true;
                return false;
            }
        }
    }

    internal void ProbeStorage(string fileDirectory)
    {
        foreach (var directory in new[] { Path.GetDirectoryName(_marker)!, fileDirectory })
        {
            using var file = new FileStream(Path.Combine(directory, $".rokat-probe-{Guid.NewGuid():N}"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
            file.WriteByte(1);
            file.Flush(flushToDisk: true);
            file.Position = 0;
            if (file.ReadByte() != 1) throw new IOException("Storage probe failed.");
        }
    }

    internal Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        if (!IsClosed || (HttpMethods.IsGet(context.Request.Method) &&
            context.Request.Path.Value is "/health/live" or "/health/ready"))
            return next(context);
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = "15";
        context.Response.Headers.CacheControl = "no-store";
        return Task.CompletedTask;
    }
}
