using Hangfire;
using Hangfire.Common;
using Hangfire.PostgreSql;
using Hangfire.Storage;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Persistence;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// The pinned Hangfire.PostgreSql storage under a split role model. A non-superuser owner installs the
/// <c>hangfire</c> schema with the library's own installer, then a runtime login that owns nothing and holds only
/// <see cref="RuntimeGrants"/> drives the storage with <c>PrepareSchemaIfNecessary = false</c>. Each test
/// constructs storage directly to avoid changing global Hangfire state.
/// </summary>
public sealed class HangfireRestrictedRolePostgresTests
{
    private const string Schema = "hangfire";

    /// <summary>The installer version for the pinned package. A package bump that adds a script fails here first.</summary>
    private const int InstalledVersion = RuntimeDatabaseVerifier.HangfireVersion;

    /// <summary>
    /// Grants for recurring jobs, queue operations and locks. The installer issues no grants, so the owner
    /// must reapply these after every install or upgrade that adds a table or sequence.
    /// </summary>
    private static string RuntimeGrants(string runtime) => $"""
        GRANT USAGE ON SCHEMA {Schema} TO {runtime};
        GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA {Schema} TO {runtime};
        GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA {Schema} TO {runtime};
        """;

    /// <summary>The synthetic recurring job target.</summary>
    public static void Noop()
    {
    }

    [PostgresTheory]
    [InlineData("REVOKE INSERT ON hangfire.job FROM {runtime}")]
    [InlineData("REVOKE USAGE ON ALL SEQUENCES IN SCHEMA hangfire FROM {runtime}")]
    [InlineData("DROP TABLE hangfire.server")]
    public async Task CurrentVersion_WithIncompleteStorage_Refused(string sql)
    {
        await using var database = await CreateInstalledAsync();
        await using var admin = await OpenAdminAsync(database);
        await ExecuteAsync(admin, sql.Replace("{runtime}", database.RuntimeRole, StringComparison.Ordinal));
        await using var runtime = await database.CreateRuntimeDataSource().OpenConnectionAsync();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RuntimeDatabaseVerifier.VerifyHangfireAsync(runtime, CancellationToken.None));
        Assert.Contains("runtime grants", error.Message);
    }

    [PostgresFact]
    public async Task RuntimePreflight_RequiresTheInstalledPackageVersion()
    {
        await using var database = await CreateInstalledAsync();
        await using var runtime = await database.CreateRuntimeDataSource().OpenConnectionAsync();
        await RuntimeDatabaseVerifier.VerifyHangfireAsync(runtime, CancellationToken.None);
        await using var admin = await OpenAdminAsync(database);
        foreach (var version in new[] { InstalledVersion - 1, InstalledVersion + 1 })
        {
            await ExecuteAsync(admin, $"UPDATE {Schema}.schema SET version = {version}");
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RuntimeDatabaseVerifier.VerifyHangfireAsync(runtime, CancellationToken.None));
            Assert.Equal(version, await SchemaVersionAsync(database));
        }
        await ExecuteAsync(admin, $"TRUNCATE {Schema}.schema");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RuntimeDatabaseVerifier.VerifyHangfireAsync(runtime, CancellationToken.None));
        await ExecuteAsync(admin, $"DROP TABLE {Schema}.schema");
        var missing = await Assert.ThrowsAsync<PostgresException>(() =>
            RuntimeDatabaseVerifier.VerifyHangfireAsync(runtime, CancellationToken.None));
        Assert.Equal(PostgresErrorCodes.UndefinedTable, missing.SqlState);
    }

    [PostgresFact]
    public async Task OwnerInstall_CreatesCurrentSchema_OwnedByOwnerOnly()
    {
        await using var database = await CreateInstalledAsync();

        Assert.Equal(InstalledVersion, await SchemaVersionAsync(database));
        await using var admin = await OpenAdminAsync(database);
        var owners = await ScalarAsync<string[]>(admin, $"""
            SELECT array_agg(DISTINCT pg_get_userbyid(c.relowner)) FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = '{Schema}'
            """);
        Assert.Equal([database.OwnerRole], owners);
    }

    [PostgresFact]
    public async Task Runtime_PersistsReadsAndRemovesRecurringJob()
    {
        await using var database = await CreateInstalledAsync();
        var storage = RuntimeStorage(database);
        var manager = new RecurringJobManager(storage);
        const string id = "restricted-role-probe";

        manager.AddOrUpdate(id, Job.FromExpression(() => Noop()), Cron.Never());

        using (var connection = storage.GetConnection())
        {
            var job = Assert.Single(connection.GetRecurringJobs());
            Assert.Equal(id, job.Id);
            Assert.Equal(Cron.Never(), job.Cron);
            Assert.Null(job.LoadException);
            Assert.Equal(nameof(Noop), job.Job.Method.Name);
        }
        await using (var admin = await OpenAdminAsync(database))
        {
            Assert.True(await ScalarAsync<long>(admin, $"SELECT count(*) FROM {Schema}.hash WHERE key = 'recurring-job:{id}'") > 0);
            Assert.Equal(0, await ScalarAsync<long>(admin, $"SELECT count(*) FROM {Schema}.lock"));
        }

        manager.RemoveIfExists(id);

        using (var connection = storage.GetConnection())
        {
            Assert.Empty(connection.GetRecurringJobs());
        }
    }

    [PostgresFact]
    public async Task RestrictedServer_ExecutesJobs_AggregatesCounters_AndExpiresOldJobs()
    {
        await using var database = await CreateInstalledAsync();
        var storage = RuntimeStorage(database, options =>
        {
            options.QueuePollInterval = TimeSpan.FromMilliseconds(100);
            options.JobExpirationCheckInterval = TimeSpan.FromSeconds(1);
            options.CountersAggregateInterval = TimeSpan.FromSeconds(1);
        });
        var client = new BackgroundJobClient(storage);
        var expired = client.Enqueue(() => Noop());
        Assert.True(client.Delete(expired));
        await using var admin = await OpenAdminAsync(database);
        await ExecuteAsync(admin, "UPDATE hangfire.job SET expireat = now() - interval '1 day' WHERE statename = 'Deleted'");
        Assert.Equal(1, await ScalarAsync<long>(admin, "SELECT count(*) FROM hangfire.job WHERE expireat < now()"));

        var active = client.Enqueue(() => Noop());
        using var server = new BackgroundJobServer(new BackgroundJobServerOptions { WorkerCount = 1 }, storage);
        const string completed = """
            SELECT EXISTS (SELECT FROM hangfire.aggregatedcounter WHERE key = 'stats:succeeded' AND value = 1)
               AND NOT EXISTS (SELECT FROM hangfire.job WHERE expireat < now())
            """;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!await ScalarAsync<bool>(admin, completed) && !timeout.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        using var connection = storage.GetConnection();
        Assert.Equal("Succeeded", connection.GetStateData(active)?.Name);
        Assert.Null(connection.GetJobData(expired));
        Assert.True(await ScalarAsync<bool>(admin, completed), "The restricted worker did not aggregate the succeeded counter.");
    }

    [PostgresFact]
    public async Task Runtime_TriggerAndRequeue_DeliverTheSameJob()
    {
        await using var database = await CreateInstalledAsync();
        var storage = RuntimeStorage(database);
        var manager = new RecurringJobManager(storage);
        const string id = "restricted-queue-probe";
        manager.AddOrUpdate(id, Job.FromExpression(() => Noop()), Cron.Never());

        manager.Trigger(id);

        using var connection = storage.GetConnection();
        var job = Assert.Single(connection.GetRecurringJobs());
        Assert.Equal("Enqueued", job.LastJobState);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using (var first = connection.FetchNextJob(["default"], timeout.Token))
        {
            Assert.Equal(job.LastJobId, first.JobId);
            first.RemoveFromQueue();
        }

        var client = new BackgroundJobClient(storage);
        Assert.True(client.Delete(job.LastJobId));
        Assert.Equal("Deleted", connection.GetStateData(job.LastJobId).Name);
        Assert.True(client.Requeue(job.LastJobId));
        using (var retry = connection.FetchNextJob(["default"], timeout.Token))
        {
            Assert.Equal(job.LastJobId, retry.JobId);
            retry.RemoveFromQueue();
        }

        await using var admin = await OpenAdminAsync(database);
        Assert.Equal(0, await ScalarAsync<long>(admin, $"SELECT count(*) FROM {Schema}.jobqueue"));
    }

    [PostgresFact]
    public async Task Runtime_DistributedLock_ExcludesSecondHolderUntilReleased()
    {
        await using var database = await CreateInstalledAsync();
        var storage = RuntimeStorage(database);
        using var first = storage.GetConnection();
        using var second = storage.GetConnection();

        using (first.AcquireDistributedLock("probe", TimeSpan.FromSeconds(1)))
        {
            Assert.Throws<PostgreSqlDistributedLockException>(() =>
                second.AcquireDistributedLock("probe", TimeSpan.FromMilliseconds(100)));
        }

        using (second.AcquireDistributedLock("probe", TimeSpan.FromSeconds(1)))
        {
        }
        await using var admin = await OpenAdminAsync(database);
        Assert.Equal(0, await ScalarAsync<long>(admin, $"SELECT count(*) FROM {Schema}.lock"));
    }

    [PostgresTheory]
    [InlineData($"CREATE TABLE {Schema}.probe (id int)")]
    [InlineData($"CREATE INDEX probe ON {Schema}.job (createdat)")]
    [InlineData($"ALTER TABLE {Schema}.job ADD COLUMN probe int")]
    [InlineData($"DROP TABLE {Schema}.lock")]
    [InlineData($"TRUNCATE {Schema}.lock")]
    [InlineData("CREATE SCHEMA probe")]
    [InlineData("CREATE TABLE public.probe (id int)")]
    public async Task Runtime_Ddl_IsRefused(string sql)
    {
        await using var database = await CreateInstalledAsync();

        var error = await RuntimeRejectAsync(database, sql);

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [PostgresFact]
    public async Task RuntimeStartupInstall_CurrentSchema_OnlyReads()
    {
        await using var database = await CreateInstalledAsync();

        using (var connection = RuntimeStorage(database, StartupInstall).GetConnection())
        {
            Assert.Empty(connection.GetRecurringJobs());
        }

        Assert.Equal(InstalledVersion, await SchemaVersionAsync(database));
    }

    [PostgresFact]
    public async Task RuntimeStartupInstall_UpgradePending_IsRefused()
    {
        await using var database = await CreatePendingUpgradeAsync();

        var error = Assert.Throws<PostgresException>(() => RuntimeStorage(database, StartupInstall));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        Assert.Equal(InstalledVersion - 1, await SchemaVersionAsync(database));
    }

    /// <summary>
    /// The library default keeps degraded mode on: after its retries the refused upgrade is swallowed, the storage
    /// constructs and hands out connections, and the pending script never runs. Retries are cut to one with a 1 ms
    /// delay so the default 30 second backoff does not slow the test.
    /// </summary>
    [PostgresFact]
    public async Task RuntimeStartupInstall_UpgradePendingInDegradedMode_StartsWithoutUpgrading()
    {
        await using var database = await CreatePendingUpgradeAsync();

        var storage = RuntimeStorage(database, options =>
        {
            StartupInstall(options);
            options.StartupConnectionMaxRetries = 1;
            options.StartupConnectionBaseDelay = TimeSpan.FromMilliseconds(1);
            options.AllowDegradedModeWithoutStorage = true;
        });
        using (var connection = storage.GetConnection())
        {
            Assert.Empty(connection.GetRecurringJobs());
        }

        Assert.Equal(InstalledVersion - 1, await SchemaVersionAsync(database));
    }

    /// <summary>
    /// Without the schema, a storage that does not prepare it constructs without touching the database. Reads fail
    /// with the real error, but the lock loop swallows every SQL error and reports only a lock timeout. A runtime
    /// login cannot create the schema itself.
    /// </summary>
    [PostgresFact]
    public async Task MissingSchema_FailsOnUse_LockMasksCause_AndRuntimeCannotInstall()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var storage = RuntimeStorage(database);

        using (var connection = storage.GetConnection())
        {
            var read = Assert.Throws<PostgresException>(() => connection.GetRecurringJobs());
            Assert.Equal(PostgresErrorCodes.UndefinedTable, read.SqlState);
            Assert.Throws<PostgreSqlDistributedLockException>(() =>
                connection.AcquireDistributedLock("probe", TimeSpan.FromMilliseconds(100)));
        }

        var install = Assert.Throws<PostgresException>(() => RuntimeStorage(database, StartupInstall));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, install.SqlState);
        await using var admin = await OpenAdminAsync(database);
        Assert.Equal(0, await ScalarAsync<long>(admin, $"SELECT count(*) FROM pg_namespace WHERE nspname = '{Schema}'"));
    }

    /// <summary>
    /// Run the library installer as the owner on an admin connection, then grant the runtime login
    /// <see cref="RuntimeGrants"/>. The fixture pre-creates the schema for the owner, who has no database
    /// <c>CREATE</c>; the installer's own <c>CREATE SCHEMA</c> is skipped because the schema exists.
    /// </summary>
    private static async Task<PostgresRestrictedRoleDatabase> CreateInstalledAsync()
    {
        var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty, Schema);
        try
        {
            await using var owner = await OpenAdminAsync(database);
            await ExecuteAsync(owner, $"SET ROLE {database.OwnerRole}");
            PostgreSqlObjectsInstaller.Install(owner, Schema);
            await ExecuteAsync(owner, RuntimeGrants(database.RuntimeRole));
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// A storage over the runtime login. Startup retries are off so failures surface at once instead of after the
    /// default backoff. A held lock pins one connection while writes take another, so the pool needs more than one.
    /// </summary>
    private static PostgreSqlStorage RuntimeStorage(PostgresRestrictedRoleDatabase database,
        Action<PostgreSqlStorageOptions>? configure = null)
    {
        var options = new PostgreSqlStorageOptions
        {
            SchemaName = Schema,
            PrepareSchemaIfNecessary = false,
            StartupConnectionMaxRetries = 0,
            AllowDegradedModeWithoutStorage = false
        };
        configure?.Invoke(options);
        return new PostgreSqlStorage(
            new DataSourceConnectionFactory(database.CreateRuntimeDataSource(builder => builder.MaxPoolSize = 4)), options);
    }

    /// <summary>The production default: the storage runs the library installer when it is constructed.</summary>
    private static void StartupInstall(PostgreSqlStorageOptions options) => options.PrepareSchemaIfNecessary = true;

    /// <summary>An installed schema whose last bundled script is marked unapplied, as after a package upgrade.</summary>
    private static async Task<PostgresRestrictedRoleDatabase> CreatePendingUpgradeAsync()
    {
        var database = await CreateInstalledAsync();
        try
        {
            await using var admin = await OpenAdminAsync(database);
            await ExecuteAsync(admin, $"UPDATE {Schema}.schema SET version = {InstalledVersion - 1}");
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private static async Task<int> SchemaVersionAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var admin = await OpenAdminAsync(database);
        return await ScalarAsync<int>(admin, $"SELECT max(version) FROM {Schema}.schema");
    }

    private static async Task<PostgresException> RuntimeRejectAsync(PostgresRestrictedRoleDatabase database, string sql)
    {
        await using var connection = await database.CreateRuntimeDataSource().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
    }

    private static async Task<NpgsqlConnection> OpenAdminAsync(PostgresRestrictedRoleDatabase database)
    {
        var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync() ?? throw new InvalidOperationException("No value returned."));
    }

    /// <summary>Hands Hangfire connections from the fixture's runtime pool, which the fixture disposes.</summary>
    private sealed class DataSourceConnectionFactory(NpgsqlDataSource dataSource) : IConnectionFactory
    {
        /// <inheritdoc />
        public NpgsqlConnection GetOrCreateConnection() => dataSource.CreateConnection();
    }
}
