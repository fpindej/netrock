using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>
/// Holds the first commit on its context until <see cref="Release"/>, so another request can run while the
/// transaction still holds its locks.
/// </summary>
internal sealed class HeldCommit : DbTransactionInterceptor
{
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Reached => _reached.Task;

    public void Release() => _released.TrySetResult();

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
        TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (_reached.TrySetResult())
        {
            await _released.Task.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        }

        return result;
    }
}
