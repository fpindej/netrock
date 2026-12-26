using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>Counts database reads in tests that enforce a query budget.</summary>
internal sealed class CommandCounter : DbCommandInterceptor
{
    /// <summary>Number of asynchronous reader commands started.</summary>
    public int Count { get; private set; }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Count++;
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }
}
