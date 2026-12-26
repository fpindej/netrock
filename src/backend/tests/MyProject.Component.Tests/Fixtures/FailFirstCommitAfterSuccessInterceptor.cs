using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace MyProject.Component.Tests.Fixtures;

internal sealed class FailFirstCommitAfterSuccessInterceptor(Func<Task>? afterCommit = null) : DbTransactionInterceptor
{
    /// <summary>Gets or sets whether the next commit fails. Turn it off while arranging the data.</summary>
    public bool Armed { get; set; } = true;

    public bool Fired { get; private set; }

    public static NpgsqlException CreateTransientException() =>
        new("simulated connection drop", new TimeoutException());

    public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (Fired || !Armed)
        {
            return;
        }

        Fired = true;
        if (afterCommit is not null)
        {
            await afterCommit();
        }

        throw CreateTransientException();
    }
}
