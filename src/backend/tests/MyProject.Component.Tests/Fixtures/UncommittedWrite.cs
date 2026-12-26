using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>
/// One write held open on its own connection, outside EF's retrying execution strategy, so a test
/// can start a competing operation and commit the write while that operation waits.
/// </summary>
internal sealed class UncommittedWrite : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction _transaction;

    private UncommittedWrite(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        _connection = connection;
        _transaction = transaction;
    }

    /// <summary>Runs one statement that must change exactly one row and leaves its transaction open.</summary>
    public static async Task<UncommittedWrite> HoldAsync(IdentityPostgresDatabase database, string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var context = database.CreateContext();
        var connection = new NpgsqlConnection(context.Database.GetConnectionString());
        try
        {
            await connection.OpenAsync();
            var transaction = await connection.BeginTransactionAsync();
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value);
            }

            Assert.Equal(1, await command.ExecuteNonQueryAsync());
            return new UncommittedWrite(connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Waits until another session of the test database is blocked on a lock.</summary>
    public static async Task WaitUntilAnotherSessionBlocksAsync(IdentityPostgresDatabase database)
    {
        await using var probe = database.CreateContext();
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var waiting = await probe.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM pg_stat_activity
                WHERE datname = current_database() AND wait_event_type = 'Lock'
                """).SingleAsync();
            if (waiting > 0)
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Fail("No session waited on the uncommitted write.");
    }

    /// <summary>Commits the held write.</summary>
    public Task CommitAsync() => _transaction.CommitAsync();

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _transaction.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
