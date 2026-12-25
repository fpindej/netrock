using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>
/// Makes parallel requests race: the first read of a table on each context waits until every participant has read
/// it, so all of them start from the same stored state.
/// </summary>
/// <param name="table">The table whose first read is held.</param>
/// <param name="participants">How many contexts must read before any continues.</param>
internal sealed class SimultaneousReadInterceptor(string table, int participants) : DbCommandInterceptor
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly TaskCompletionSource _everyoneRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<Guid> _contexts = [];

    /// <summary>Asserts that the requests really raced, so a renamed table cannot quietly disable the test.</summary>
    public void AssertRaced() => Assert.True(_everyoneRead.Task.IsCompletedSuccessfully);

    /// <inheritdoc />
    public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
        CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } context && command.CommandText.Contains($"\"{table}\"", StringComparison.Ordinal))
        {
            lock (_contexts)
            {
                if (!_contexts.Add(context.ContextId.InstanceId))
                {
                    return result;
                }

                if (_contexts.Count == participants)
                {
                    _everyoneRead.SetResult();
                }
            }

            await _everyoneRead.Task.WaitAsync(Timeout, cancellationToken);
        }

        return result;
    }
}
