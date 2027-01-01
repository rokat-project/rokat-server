using System.ComponentModel;
using System.Diagnostics;
using Rokat.Application.Files;

namespace Rokat.Infrastructure.Files;

/// <summary>Runs preview decoder processes with bounded output, memory, CPU time and cancellation.</summary>
internal static class FilePreviewProcess
{
    private const long MaximumResidentBytes = 512L * 1024 * 1024;

    internal static async Task<(int ExitCode, byte[] Output)> RunAsync(string executable, List<string> arguments,
        int maximumOutputBytes, CancellationToken cancellationToken, byte[]? input = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };
        if (OperatingSystem.IsLinux())
        {
            // Kernel limits apply before loading the decoder, even between RSS watchdog samples.
            // Address space is deliberately larger than RSS to allow shared libraries and mappings.
            start.FileName = "/usr/bin/prlimit";
            start.ArgumentList.Add("--as=1610612736");
            start.ArgumentList.Add("--cpu=60");
            start.ArgumentList.Add("--nofile=64");
            start.ArgumentList.Add("--core=0");
            start.ArgumentList.Add("--");
            start.ArgumentList.Add(executable);
        }

        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        start.Environment["OMP_NUM_THREADS"] = "1";
        start.Environment["OPENBLAS_NUM_THREADS"] = "1";
        using var process = new Process();
        process.StartInfo = start;
        try
        {
            process.Start();
        }
        catch (Win32Exception exception)
        {
            throw new FilePreviewInfrastructureException(
                "FFmpeg/FFprobe or the Linux prlimit launcher is not installed.", exception);
        }

        Task<byte[]>? output = null;
        Task? errors = null, memory = null, writing = null;
        try
        {
            try
            {
                process.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch (Exception exception) when (exception is Win32Exception or InvalidOperationException
                                                  or PlatformNotSupportedException)
            {
            }

            output = ReadOutputAsync(process, maximumOutputBytes, cancellationToken);
            errors = DrainErrorsAsync(process, cancellationToken);
            memory = WatchMemoryAsync(process, cancellationToken);
            writing = WriteInputAsync(process, input, cancellationToken);
            await Task.WhenAll(process.WaitForExitAsync(cancellationToken), output, errors, memory, writing)
                .ConfigureAwait(false);
            if (process.ExitCode is 126 or 127)
                throw new FilePreviewInfrastructureException(
                    "FFmpeg or FFprobe could not be executed by the resource limiter.");
            return (process.ExitCode, await output.ConfigureAwait(false));
        }
        finally
        {
            // Disposing Process only releases handles: explicitly terminate and reap the child first.
            Kill(process);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            if (output is not null && errors is not null && memory is not null && writing is not null)
                try
                {
                    await Task.WhenAll(output, errors, memory, writing).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    /* The original failure is propagated after every pipe/watch task has stopped. */
                }
        }
    }

    private static async Task WriteInputAsync(Process process, byte[]? input, CancellationToken cancellationToken)
    {
        try
        {
            if (input is not null)
                await process.StandardInput.BaseStream.WriteAsync(input, cancellationToken).ConfigureAwait(false);
            process.StandardInput.Close();
        }
        catch
        {
            Kill(process);
            throw;
        }
    }

    private static async Task<byte[]> ReadOutputAsync(Process process, int maximumBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            using var output = new MemoryStream();
            var buffer = new byte[16 * 1024];
            while (true)
            {
                var read = await process.StandardOutput.BaseStream.ReadAsync(buffer, cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                    return output.Length == output.Capacity ? output.GetBuffer() : output.ToArray();
                if (output.Length + read > maximumBytes) throw new FilePreviewBudgetException(maximumBytes + 1);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            Kill(process);
            throw;
        }
    }

    private static async Task DrainErrorsAsync(Process process, CancellationToken cancellationToken)
    {
        try
        {
            // Never buffer the whole stderr or log untrusted filenames/metadata from uploaded files.
            var buffer = new byte[4096];
            while (await process.StandardError.BaseStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) !=
                   0)
            {
            }
        }
        catch
        {
            Kill(process);
            throw;
        }
    }

    private static async Task WatchMemoryAsync(Process process, CancellationToken cancellationToken)
    {
        try
        {
            while (!process.HasExited)
            {
                process.Refresh();
                long resident;
                TimeSpan cpu;
                try
                {
                    resident = process.WorkingSet64;
                    cpu = process.TotalProcessorTime;
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    return;
                }

                if (resident > MaximumResidentBytes)
                    throw new FilePreviewDecodeException("FFmpeg exceeded its 512 MiB resident memory limit.",
                        true);
                if (cpu > TimeSpan.FromSeconds(60))
                    throw new FilePreviewDecodeException("FFmpeg exceeded its 60 second CPU time limit.",
                        true);
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            Kill(process);
            throw;
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(true);
        }
        catch (InvalidOperationException)
        {
            /* The child exited between the status check and termination. */
        }
    }
}
