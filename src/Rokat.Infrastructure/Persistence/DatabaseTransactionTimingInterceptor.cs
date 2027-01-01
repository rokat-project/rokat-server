using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Measures transaction begin, commit, rollback and failed boundaries separately from SQL execution.</summary>
internal sealed class DatabaseTransactionTimingInterceptor : DbTransactionInterceptor
{
    public static DatabaseTransactionTimingInterceptor Instance { get; } = new();

    public override DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData,
        DbTransaction result)
    {
        RequestOperationTiming.Current?.Transaction(eventData.Duration);
        return result;
    }

    public override ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result, CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult(TransactionStarted(connection, eventData, result));
    }

    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
    {
        RequestOperationTiming.Current?.Transaction(eventData.Duration);
    }

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        TransactionCommitted(transaction, eventData);
        return Task.CompletedTask;
    }

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData)
    {
        RequestOperationTiming.Current?.Transaction(eventData.Duration);
    }

    public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        TransactionRolledBack(transaction, eventData);
        return Task.CompletedTask;
    }

    public override void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData)
    {
        RequestOperationTiming.Current?.Transaction(eventData.Duration);
    }

    public override Task TransactionFailedAsync(DbTransaction transaction, TransactionErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        TransactionFailed(transaction, eventData);
        return Task.CompletedTask;
    }
}
