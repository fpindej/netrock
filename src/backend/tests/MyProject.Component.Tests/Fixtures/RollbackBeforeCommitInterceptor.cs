using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>Simulates a competing change between a failed commit and a retry.</summary>
internal sealed class RollbackBeforeCommitInterceptor(Func<Task> afterRollback) : DbTransactionInterceptor
{
    public bool Fired { get; private set; }

    /// <inheritdoc />
    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
        TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (Fired)
        {
            return result;
        }

        Fired = true;
        await transaction.RollbackAsync(cancellationToken);
        await afterRollback();
        throw FailFirstCommitAfterSuccessInterceptor.CreateTransientException();
    }
}
