using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Rokat.Domain.Operations;
using Rokat.Server.Configuration;

namespace Rokat.Server.Diagnostics;

/// <summary>Logs actionable startup stages and failure locations without exception messages, configuration values or SQL.</summary>
internal static class StartupFailureDiagnostics
{
    public static void Report(Serilog.ILogger logger, string stage, Exception exception)
    {
        var (code, setting, hint) = exception switch
        {
            RokatConfigurationException failure => (failure.DiagnosticCode, failure.Setting, failure.Message),
            InvalidDataException failure when failure.Message.StartsWith("Transport identity", StringComparison.Ordinal)
                => ("transport_identity_invalid", "Rokat:SecretDirectory",
                    "Restore the matching transport-identity.v1 and database from the protected backup."),
            ArgumentOutOfRangeException { ParamName: "initialName" } => ("configuration_name_invalid",
                "Rokat:Name", $"The initial server name cannot exceed {ServerSettings.MaximumNameLength} characters."),
            OptionsValidationException => ("configuration_validation_failed", "unspecified",
                "Check the Rokat configuration sections."),
            JsonException => ("configuration_json_invalid", "unspecified", "Check JSON syntax in the configuration file."),
            UnauthorizedAccessException => ("startup_access_denied", "unspecified",
                "Check service identity and mounted file/directory permissions."),
            IOException => ("startup_io_failed", "unspecified",
                "Check files, volume availability, free disk space and listener port conflicts."),
            _ => ("startup_failed", "unspecified", Hint(stage))
        };
        var types = new List<string>();
        for (var current = exception; current is not null && types.Count < 8; current = current.InnerException)
            types.Add(current.GetType().FullName ?? current.GetType().Name);
        var locations = new StackTrace(exception, false).GetFrames()
            .Select(frame => frame.GetMethod())
            .Where(method => method?.DeclaringType?.Namespace?.StartsWith("Rokat.", StringComparison.Ordinal) == true)
            .Take(6)
            .Select(method => $"{method!.DeclaringType!.FullName}.{method.Name}");
        // Never pass the exception itself to Serilog: providers can embed SQL, URLs and credentials.
        logger.Fatal(
            "Server startup failed: code={FailureCode}; stage={StartupStage}; setting={Setting}; detail={SafeDetail}; errorTypes={ErrorTypes}; hresult={HResult}; source={FailureSource}",
            code, stage, setting, hint, string.Join(" -> ", types),
            exception.HResult, string.Join(" -> ", locations));
    }

    private static string Hint(string stage)
    {
        return stage switch
        {
            "configuration-load" => "Check configuration file syntax and command-line argument structure.",
            "logging-initialize" =>
                "Check the log directory and service write permissions; this error uses the console fallback.",
            "configuration-validate" => "Check setting names, value types and media endpoints.",
            "sfu-credentials" => "Check that the shared runtime volume is mounted and writable by the server.",
            "storage-initialize" => "Check data/file directory permissions and mounted volumes.",
            "database-configure" => "Check provider configuration, mounted password file and database options.",
            "host-build" or "services-register" =>
                "Check service registration and dependency construction at the reported source.",
            "credentials-lock" => "Check the secret volume permissions and exclusive lifecycle lock.",
            "database-initialize" or "credentials-rotate" =>
                "Check database connectivity/readiness, storage engine/schema and persisted credential files.",
            "creator-recovery" =>
                "Check the existing profile identity and database access while the server is stopped.",
            "media-cleanup" => "Check persisted media state and database access.",
            "profile-index-initialize" => "Check stored profile media and file access.",
            "http-start" => "Check listener addresses/ports, certificates and hosted service startup.",
            _ => "Use the startup stage and source to locate the failure; raw exception text is intentionally omitted."
        };
    }
}
