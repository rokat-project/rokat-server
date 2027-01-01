using System.Data.Common;
using MySqlConnector;

namespace Rokat.Server.Diagnostics;

/// <summary>Contains fixed, non-sensitive identifiers and retry state for worker failure records.</summary>
public sealed record SafeWorkerFailureContext(
    Guid? EventId = null,
    Guid? ScopeId = null,
    int? Attempt = null,
    DateTimeOffset? RetryAt = null,
    Guid? DeliveryId = null,
    string? DeliveryKind = null,
    Guid? InstallationId = null,
    Guid? AdmissionId = null,
    string? Direction = null,
    string? Method = null,
    long? SuppressedFailures = null,
    double? ElapsedMilliseconds = null,
    double? DeadlineMilliseconds = null);

/// <summary>Reports worker failure causes and numeric provider codes while excluding exception messages, SQL and user data.</summary>
public static class SafeWorkerFailure
{
    public static void Write(ILogger logger, Exception exception, string operation, LogLevel level = LogLevel.Warning,
        string? requestId = null, string? failureCode = null,
        SafeWorkerFailureContext? context = null)
    {
        if (!logger.IsEnabled(level)) return;

        var types = new List<string>();
        var codes = new List<int>();
        for (var cause = exception; cause is not null && types.Count < 6; cause = cause.InnerException)
        {
            types.Add(cause.GetType().FullName ?? cause.GetType().Name);
            if (cause is DbException database) codes.Add(database.ErrorCode);
            if (cause is MySqlException mariaDb) codes.Add(mariaDb.Number);
        }

        logger.Log(level,
            "Worker failure. RequestId={RequestId} Operation={Operation} FailureCode={FailureCode} ErrorType={ErrorType} InnerErrorTypes={InnerErrorTypes} ProviderCodes={ProviderCodes} EventId={EventId} ScopeId={ScopeId} Attempt={Attempt} RetryAt={RetryAt} DeliveryId={DeliveryId} DeliveryKind={DeliveryKind} InstallationId={InstallationId} AdmissionId={AdmissionId} Direction={Direction} Method={Method} SuppressedFailures={SuppressedFailures} ElapsedMilliseconds={ElapsedMilliseconds} DeadlineMilliseconds={DeadlineMilliseconds}",
            requestId ?? string.Empty, operation, failureCode ?? "WorkerFailure", types[0],
            types.Skip(1).ToArray(), codes.Distinct().ToArray(), context?.EventId, context?.ScopeId,
            context?.Attempt, context?.RetryAt, context?.DeliveryId, context?.DeliveryKind,
            context?.InstallationId, context?.AdmissionId, context?.Direction, context?.Method,
            context?.SuppressedFailures, context?.ElapsedMilliseconds, context?.DeadlineMilliseconds);
    }
}
