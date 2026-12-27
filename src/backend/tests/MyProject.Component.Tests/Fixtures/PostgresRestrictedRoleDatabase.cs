using System.Net;
using System.Security.Cryptography;
using Npgsql;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>
/// One disposable database with two random cluster roles: a non-superuser owner that owns the schema, and a
/// runtime login that is neither owner, superuser nor member of any role and cannot bypass row security.
/// Runtime tests connect as that login through their own pooled data source, so nothing they run can
/// <c>RESET ROLE</c> back to elevated privileges. Disposal drops the database and both roles, also when
/// creation fails midway.
/// </summary>
/// <remarks>
/// Roles outlive databases, so this fixture refuses to run unless the configured server is a loopback
/// PostgreSQL with a test_disposable maintenance database, no application databases, and the configured login is a
/// superuser (it creates roles and switches to the owner to build the schema).
/// </remarks>
internal sealed class PostgresRestrictedRoleDatabase : IAsyncDisposable
{
    /// <summary>The schema the setup SQL runs in, owned by <see cref="OwnerRole"/>.</summary>
    internal const string Schema = "app";

    private readonly string _admin;
    private readonly string _runtimePassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private readonly List<NpgsqlDataSource> _dataSources = [];
    private PostgresTestDatabase? _database;
    private bool _disposed;

    private PostgresRestrictedRoleDatabase(string admin)
    {
        _admin = admin;
        var suffix = Guid.NewGuid().ToString("N");
        OwnerRole = $"test_owner_{suffix}";
        RuntimeRole = $"test_runtime_{suffix}";
    }

    /// <summary>The non-login, non-superuser role that owns every object in <see cref="Schema"/>.</summary>
    internal string OwnerRole { get; }

    /// <summary>The restricted login used by runtime connections.</summary>
    internal string RuntimeRole { get; }

    /// <summary>The disposable database's name.</summary>
    internal string DatabaseName => Database.Name;

    /// <summary>A superuser connection to this database for seeding and inspecting committed state. It bypasses row security.</summary>
    internal string AdminConnectionString => Database.ConnectionString;

    private PostgresTestDatabase Database =>
        _database ?? throw new InvalidOperationException("The database has not been created.");

    /// <summary>
    /// Create the roles and database, run <paramref name="ownerSql"/> as <see cref="OwnerRole"/> with
    /// <see cref="Schema"/> as the search path, then grant the runtime role data manipulation only
    /// (no <c>TRUNCATE</c>, <c>REFERENCES</c> or <c>TRIGGER</c>) on every table in the schema.
    /// </summary>
    /// <param name="ownerSql">Setup SQL run as <see cref="OwnerRole"/>.</param>
    /// <param name="ownedSchemas">
    /// Further schemas created for <see cref="OwnerRole"/> before <paramref name="ownerSql"/> runs, such as the
    /// application's own schemas, so its DDL can create objects there without database-level <c>CREATE</c>.
    /// The runtime role gets the same grants on them as on <see cref="Schema"/>.
    /// </param>
    internal static async Task<PostgresRestrictedRoleDatabase> CreateAsync(string ownerSql,
        params IReadOnlyCollection<string> ownedSchemas)
    {
        using var identifiers = new NpgsqlCommandBuilder();
        var schemas = ownedSchemas.Prepend(Schema).Distinct(StringComparer.Ordinal)
            .Select(identifiers.QuoteIdentifier).ToArray();

        var admin = PostgresFactAttribute.ConnectionString
            ?? throw new InvalidOperationException("A disposable PostgreSQL test server is required.");
        await EnsureDisposableServerAsync(admin);

        var fixture = new PostgresRestrictedRoleDatabase(admin);
        try
        {
            // Identifiers and the hex password cannot be parameterized; all of them are generated here.
            await ExecuteAsync(admin, $"""
                CREATE ROLE {fixture.OwnerRole} NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS;
                CREATE ROLE {fixture.RuntimeRole} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS
                    CONNECTION LIMIT 8 PASSWORD '{fixture._runtimePassword}';
                """);
            fixture._database = await PostgresTestDatabase.CreateAsync();
            await ExecuteAsync(admin, $"""
                REVOKE ALL ON DATABASE {fixture.DatabaseName} FROM PUBLIC;
                GRANT CONNECT ON DATABASE {fixture.DatabaseName} TO {fixture.RuntimeRole};
                """);
            var list = string.Join(", ", schemas);
            await ExecuteAsync(fixture.AdminConnectionString, $"""
                REVOKE ALL ON SCHEMA public FROM PUBLIC;
                {string.Concat(schemas.Select(name => $"CREATE SCHEMA {name} AUTHORIZATION {fixture.OwnerRole};"))}
                SET ROLE {fixture.OwnerRole};
                SET search_path = {Schema};
                {ownerSql}
                GRANT USAGE ON SCHEMA {list} TO {fixture.RuntimeRole};
                GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA {list} TO {fixture.RuntimeRole};
                GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA {list} TO {fixture.RuntimeRole};
                RESET ROLE;
                """);
            return fixture;
        }
        catch
        {
            await fixture.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// A pooled data source that logs in as <see cref="RuntimeRole"/>. The default single-connection pool makes
    /// every open reuse the same server process. The fixture disposes it.
    /// </summary>
    internal NpgsqlDataSource CreateRuntimeDataSource(Action<NpgsqlConnectionStringBuilder>? configure = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(AdminConnectionString)
        {
            Username = RuntimeRole,
            Password = _runtimePassword,
            Pooling = true,
            MinPoolSize = 0,
            MaxPoolSize = 1
        };
        configure?.Invoke(builder);
        var dataSource = NpgsqlDataSource.Create(builder);
        _dataSources.Add(dataSource);
        return dataSource;
    }

    /// <summary>Whether a role with the given name still exists on the server.</summary>
    internal static async Task<bool> RoleExistsAsync(string role)
    {
        await using var connection = new NpgsqlConnection(PostgresFactAttribute.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = @name)", connection);
        command.Parameters.AddWithValue("name", role);
        return await command.ExecuteScalarAsync() is true;
    }

    /// <summary>Whether a database with the given name still exists on the server.</summary>
    internal static async Task<bool> DatabaseExistsAsync(string database)
    {
        await using var connection = new NpgsqlConnection(PostgresFactAttribute.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = @name)", connection);
        command.Parameters.AddWithValue("name", database);
        return await command.ExecuteScalarAsync() is true;
    }

    /// <summary>Close runtime pools, drop the database and drop both roles. Every step runs even if an earlier one fails.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        var failures = new List<Exception>();
        foreach (var dataSource in _dataSources)
        {
            await AttemptAsync(failures, async () => await dataSource.DisposeAsync());
        }
        if (_database is not null)
        {
            await AttemptAsync(failures, async () => await _database.DisposeAsync());
        }
        await AttemptAsync(failures, () => ExecuteAsync(_admin, $"DROP ROLE IF EXISTS {RuntimeRole}"));
        await AttemptAsync(failures, () => ExecuteAsync(_admin, $"DROP ROLE IF EXISTS {OwnerRole}"));

        if (failures.Count > 0)
        {
            throw new AggregateException("Failed to clean up the restricted-role test database.", failures);
        }
    }

    private static async Task AttemptAsync(List<Exception> failures, Func<Task> step)
    {
        try
        {
            await step();
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }
    }

    /// <summary>Rejects unmarked databases and ambiguous hosts before opening a connection.</summary>
    internal static void ValidateTarget(string admin)
    {
        var target = new NpgsqlConnectionStringBuilder(admin);
        if (target.Database != "test_disposable" || !IPAddress.TryParse(target.Host, out var address)
            || !IPAddress.IsLoopback(address))
        {
            throw new InvalidOperationException(
                "Restricted-role tests require test_disposable on a loopback IP. Run src/backend/test-postgres.sh.");
        }
    }

    private static async Task EnsureDisposableServerAsync(string admin)
    {
        ValidateTarget(admin);

        await using var connection = new NpgsqlConnection(admin);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT (SELECT rolsuper FROM pg_roles WHERE rolname = current_user),
                   (SELECT count(*) FROM pg_database
                    WHERE NOT datistemplate AND datname NOT IN ('postgres', 'test_disposable')
                      AND datname !~ '^test_[0-9a-f]{32}$')
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        if (!reader.GetBoolean(0))
        {
            throw new InvalidOperationException("Restricted-role tests need a superuser login on the disposable server.");
        }
        if (reader.GetInt64(1) != 0)
        {
            throw new InvalidOperationException(
                "Refusing to create roles: the server holds databases other than 'postgres' and test databases.");
        }
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
