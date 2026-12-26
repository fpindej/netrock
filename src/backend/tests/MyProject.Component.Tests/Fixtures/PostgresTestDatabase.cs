using Npgsql;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>Owns one empty database on the disposable PostgreSQL test server.</summary>
internal sealed class PostgresTestDatabase : IAsyncDisposable
{
    private readonly string _admin;
    private readonly string _name = $"test_{Guid.NewGuid():N}";

    private PostgresTestDatabase(string admin)
    {
        _admin = admin;
        ConnectionString = new NpgsqlConnectionStringBuilder(admin) { Database = _name }.ConnectionString;
    }

    /// <summary>The generated database name.</summary>
    internal string Name => _name;

    /// <summary>Connection scoped to this test, never the maintenance database.</summary>
    internal string ConnectionString { get; }

    /// <summary>Create a unique database without modifying the server's existing databases.</summary>
    internal static async Task<PostgresTestDatabase> CreateAsync()
    {
        var database = new PostgresTestDatabase(PostgresFactAttribute.ConnectionString
            ?? throw new InvalidOperationException("A disposable PostgreSQL test server is required."));
        await database.ExecuteAsync($"CREATE DATABASE {database._name}");
        return database;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await using var target = new NpgsqlConnection(ConnectionString);
        NpgsqlConnection.ClearPool(target);
        await ExecuteAsync($"DROP DATABASE IF EXISTS {_name} WITH (FORCE)");
    }

    // PostgreSQL cannot parameterize identifiers. Only the internally generated GUID name is used.
    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_admin);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
