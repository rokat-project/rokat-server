using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Counts completed and failed command execution without reading command text or parameter values.</summary>
internal sealed class DatabaseTimingInterceptor : DbCommandInterceptor
{
    public static DatabaseTimingInterceptor Instance { get; } = new();

    public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData,
        DbDataReader result)
    {
        RequestOperationTiming.Current?.Command(eventData.Duration);
        return result;
    }

    public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
        DbDataReader result, CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult(ReaderExecuted(command, eventData, result));
    }

    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        RequestOperationTiming.Current?.Command(eventData.Duration);
        return result;
    }

    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
        int result, CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult(NonQueryExecuted(command, eventData, result));
    }

    public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
    {
        RequestOperationTiming.Current?.Command(eventData.Duration);
        return result;
    }

    public override ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
        object? result, CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult(ScalarExecuted(command, eventData, result));
    }

    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData)
    {
        RequestOperationTiming.Current?.Command(eventData.Duration, true);
    }

    public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        CommandFailed(command, eventData);
        return Task.CompletedTask;
    }
}
