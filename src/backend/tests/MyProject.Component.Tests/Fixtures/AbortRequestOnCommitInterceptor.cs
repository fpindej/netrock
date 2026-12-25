using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>
/// Aborts the request as the first armed commit starts, so a commit that takes the request's token fails.
/// </summary>
internal sealed class AbortRequestOnCommitInterceptor : DbTransactionInterceptor
{
    /// <summary>Gets or sets the request to abort. Nothing happens while it is null.</summary>
    public CancellationTokenSource? Request { get; set; }

    /// <inheritdoc />
    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
        TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (Request is { } request)
        {
            Request = null;
            await request.CancelAsync();
        }

        return result;
    }
}
