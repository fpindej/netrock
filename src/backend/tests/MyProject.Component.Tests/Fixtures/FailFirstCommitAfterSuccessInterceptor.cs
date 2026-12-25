using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>
/// Lets the first commit of an explicit transaction reach the database, then reports a transient connection
/// failure, the way a connection that drops before the commit acknowledgement arrives does.
/// </summary>
internal sealed class FailFirstCommitAfterSuccessInterceptor : DbTransactionInterceptor
{
    /// <summary>Gets whether the simulated failure was raised.</summary>
    public bool Fired { get; private set; }

    /// <summary>A connection failure the Npgsql execution strategy treats as transient and retries.</summary>
    public static NpgsqlException CreateTransientException() =>
        new("simulated connection drop", new TimeoutException());

    /// <inheritdoc />
    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (Fired)
        {
            return Task.CompletedTask;
        }

        Fired = true;
        throw CreateTransientException();
    }
}
