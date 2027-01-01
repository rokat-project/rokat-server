using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Rokat.Application.Persistence;
using Rokat.Application.Security;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Server.Diagnostics;

/// <summary>Shares readiness transition deduplication across health check probe instances.</summary>
public sealed class DatabaseReadinessLogState
{
    private string _lastState = string.Empty;

    public bool ShouldLog(string state)
    {
        return !string.Equals(Interlocked.Exchange(ref _lastState, state), state, StringComparison.Ordinal);
    }
}

/// <summary>Reports readiness when durable server identity and any pending initial setup agree.</summary>
public sealed class DatabaseReadinessHealthCheck(
    RokatDbContext database,
    SetupPasswordFileStore? setupPasswordFile = null,
    ISecretHasher? hasher = null,
    IDatabaseProviderAdapter? provider = null,
    ILogger<DatabaseReadinessHealthCheck>? logger = null,
    DatabaseReadinessLogState? logState = null) : IHealthCheck
{
    private readonly SetupPasswordFileStore _setupPasswordFile =
        setupPasswordFile ?? new SetupPasswordFileStore(Path.Combine(".local", "server-secrets"));
    private readonly ISecretHasher _hasher = hasher ?? new PasswordHasherAdapter();
    private readonly ILogger<DatabaseReadinessHealthCheck> _logger = logger ?? NullLogger<DatabaseReadinessHealthCheck>.Instance;
    private readonly DatabaseReadinessLogState _logState = logState ?? new DatabaseReadinessLogState();

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await DatabaseConnectionLease.OpenAsync(database, cancellationToken);
            if (!await database.Database.CanConnectAsync(cancellationToken))
                return Report(HealthCheckResult.Unhealthy("Database is unavailable."), "DatabaseUnavailable");

            var settings = await database.ServerSettings.AsNoTracking()
                .Select(row => new { row.CreatorUserId, row.BootstrapPasswordHash })
                .SingleOrDefaultAsync(cancellationToken);
            if (settings is null)
                return Report(HealthCheckResult.Unhealthy("Server initialization is incomplete."),
                    "ServerInitializationIncomplete");

            if (!settings.CreatorUserId.HasValue &&
                !await HasValidSetupPasswordAsync(settings.BootstrapPasswordHash, cancellationToken))
                return Report(HealthCheckResult.Unhealthy("Initial setup is incomplete."), "InitialSetupIncomplete");

            return Report(HealthCheckResult.Healthy($"Database provider: {provider?.Provider.ToString() ?? "unknown"}."),
                "Ready");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Never expose a connection string or exception message from diagnostics.
            return Report(HealthCheckResult.Unhealthy("Database readiness check failed."),
                "DatabaseReadinessCheckFailed", exception);
        }
    }

    private async Task<bool> HasValidSetupPasswordAsync(string? hash, CancellationToken cancellationToken)
    {
        var password = await _setupPasswordFile.ReadAsync(cancellationToken);
        return hash is not null && password is not null && _hasher.Verify(password, hash);
    }

    private HealthCheckResult Report(HealthCheckResult result, string failureCode, Exception? exception = null)
    {
        // Failure codes are fixed state keys, so healthy probes need no interpolated key allocation.
        if (!_logState.ShouldLog(failureCode)) return result;

        if (exception is not null)
        {
            SafeWorkerFailure.Write(_logger, exception, "DatabaseReadiness", LogLevel.Error,
                failureCode: failureCode);
        }
        else
        {
            var level = result.Status == HealthStatus.Healthy ? LogLevel.Information : LogLevel.Warning;
            if (_logger.IsEnabled(level))
                _logger.Log(level,
                    "Readiness state changed. RequestId={RequestId} Operation={Operation} FailureCode={FailureCode} ErrorType={ErrorType} ReadinessStatus={ReadinessStatus}",
                    string.Empty, "DatabaseReadiness", failureCode, string.Empty, result.Status.ToString());
        }

        return result;
    }
}
