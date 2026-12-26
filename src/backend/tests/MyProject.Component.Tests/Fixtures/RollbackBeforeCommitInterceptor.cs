using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>Simulates a competing change between a failed commit and a retry.</summary>
internal sealed class RollbackBeforeCommitInterceptor(Func<Task> afterRollback) : DbTransactionInterceptor
{
    private bool _fired;

    /// <inheritdoc />
    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
        TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (_fired)
        {
            return result;
        }

        _fired = true;
        await transaction.RollbackAsync(cancellationToken);
        await afterRollback();
        throw FailFirstCommitAfterSuccessInterceptor.CreateTransientException();
    }
}
