using MyProject.Component.Tests.Fixtures;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// Prototype evidence for PostgreSQL row security with transaction-local workspace scope. A representative
/// tenant table with a composite key and a composite self reference is forced under row security and read and
/// written by a genuine non-owner, non-superuser, non-bypass login through real Npgsql pooling. Committed state
/// is inspected through a separate superuser connection. For the deployed policies, see
/// <see cref="WorkspaceScopeReusePostgresTests"/>.
/// </summary>
public sealed class WorkspaceRowSecurityPostgresTests
{
    private const string ScopeSetting = "app.tenant_id";

    // NULLIF matters: once a backend has set the custom setting locally, current_setting returns '' rather than
    // NULL in later transactions, and a bare ''::uuid cast would raise instead of denying.
    private const string Schema = """
        CREATE TABLE tenants (id uuid PRIMARY KEY);
        CREATE TABLE documents (
            tenant_id uuid NOT NULL REFERENCES tenants (id),
            id uuid NOT NULL,
            parent_id uuid,
            title text NOT NULL,
            PRIMARY KEY (tenant_id, id),
            CONSTRAINT documents_parent_fk FOREIGN KEY (tenant_id, parent_id) REFERENCES documents (tenant_id, id));
        ALTER TABLE tenants ENABLE ROW LEVEL SECURITY;
        ALTER TABLE tenants FORCE ROW LEVEL SECURITY;
        CREATE POLICY tenants_scope ON tenants
            USING (id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);
        ALTER TABLE documents ENABLE ROW LEVEL SECURITY;
        ALTER TABLE documents FORCE ROW LEVEL SECURITY;
        CREATE POLICY documents_scope ON documents
            USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);
        """;

    private const string TitlesSql = "SELECT title FROM app.documents ORDER BY title COLLATE \"C\"";

    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _root = Guid.NewGuid();
    private readonly Guid _child = Guid.NewGuid();
    private readonly Guid _onlyA = Guid.NewGuid();
    private readonly Guid _onlyB = Guid.NewGuid();

    private sealed record Row(Guid TenantId, Guid Id, Guid? ParentId, string Title);

    [Theory]
    [InlineData("Host=127.0.0.1;Database=postgres")]
    [InlineData("Host=127.0.0.1;Database=test_project")]
    [InlineData("Host=192.0.2.1;Database=test_disposable")]
    [InlineData("Host=127.0.0.1,127.0.0.2;Database=test_disposable")]
    public void RestrictedRoleFixture_RejectsUnmarkedOrAmbiguousServerBeforeConnection(string target) =>
        Assert.Throws<InvalidOperationException>(() => PostgresRestrictedRoleDatabase.ValidateTarget(target));

    [PostgresFact]
    public async Task RuntimeRole_Attributes_AreNotOwnerSuperuserBypassOrMember()
    {
        await using var database = await CreateSeededAsync();
        await using var connection = await database.CreateRuntimeDataSource().OpenConnectionAsync();

        await using var command = new NpgsqlCommand("""
            SELECT current_user::text, r.rolsuper, r.rolbypassrls, r.rolcreaterole, r.rolcreatedb, r.rolinherit,
                   (SELECT count(*) FROM pg_auth_members m WHERE m.member = r.oid),
                   (SELECT tableowner::text FROM pg_tables WHERE schemaname = 'app' AND tablename = 'documents'),
                   (SELECT relforcerowsecurity FROM pg_class WHERE oid = 'app.documents'::regclass)
            FROM pg_roles r WHERE r.rolname = current_user
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(database.RuntimeRole, reader.GetString(0));
        Assert.False(reader.GetBoolean(1));
        Assert.False(reader.GetBoolean(2));
        Assert.False(reader.GetBoolean(3));
        Assert.False(reader.GetBoolean(4));
        Assert.False(reader.GetBoolean(5));
        Assert.Equal(0, reader.GetInt64(6));
        Assert.Equal(database.OwnerRole, reader.GetString(7));
        Assert.True(reader.GetBoolean(8));
    }

    [PostgresTheory]
    [InlineData("SET ROLE {owner}")]
    [InlineData("SET ROLE {admin}")]
    [InlineData("SET SESSION AUTHORIZATION {admin}")]
    [InlineData("ALTER TABLE app.documents DISABLE ROW LEVEL SECURITY")]
    [InlineData("ALTER TABLE app.documents NO FORCE ROW LEVEL SECURITY")]
    [InlineData("DROP POLICY documents_scope ON app.documents")]
    [InlineData("CREATE POLICY open_read ON app.documents USING (true)")]
    [InlineData("TRUNCATE app.documents")]
    [InlineData("SET row_security = off; SELECT count(*) FROM app.documents")]
    public async Task RuntimeRole_PrivilegedStatement_IsRejected(string template)
    {
        await using var database = await CreateSeededAsync();
        var admin = new NpgsqlCommandBuilder().QuoteIdentifier(
            new NpgsqlConnectionStringBuilder(database.AdminConnectionString).Username!);
        var sql = template.Replace("{owner}", database.OwnerRole).Replace("{admin}", admin);
        await using var connection = await database.CreateRuntimeDataSource().OpenConnectionAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, null, sql));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        await ExecuteAsync(connection, null, "RESET ROLE");
        Assert.Equal(database.RuntimeRole, await ScalarAsync(connection, null, "SELECT current_user::text"));
        Assert.Equal(SeedRows(), await CommittedRowsAsync(database));
    }

    [PostgresFact]
    public async Task Dispose_WithOpenRuntimePool_DropsDatabaseAndBothRoles()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(Schema);
        await using var connection = await database.CreateRuntimeDataSource().OpenConnectionAsync();

        await database.DisposeAsync();

        Assert.False(await PostgresRestrictedRoleDatabase.DatabaseExistsAsync(database.DatabaseName));
        Assert.False(await PostgresRestrictedRoleDatabase.RoleExistsAsync(database.RuntimeRole));
        Assert.False(await PostgresRestrictedRoleDatabase.RoleExistsAsync(database.OwnerRole));
    }

    [PostgresFact]
    public async Task CreateAsync_FailingOwnerSetup_DropsDatabaseAndBothRoles()
    {
        // The failing setup runs as the owner, so its error names the generated owner role and database.
        var error = await Assert.ThrowsAsync<PostgresException>(() => PostgresRestrictedRoleDatabase.CreateAsync(
            "DO $$ BEGIN RAISE EXCEPTION '% %', current_user, current_database(); END $$;"));
        var names = error.MessageText.Split(' ');
        var owner = names[0];
        var runtime = owner.Replace("test_owner_", "test_runtime_", StringComparison.Ordinal);

        Assert.StartsWith("test_owner_", owner, StringComparison.Ordinal);
        Assert.False(await PostgresRestrictedRoleDatabase.DatabaseExistsAsync(names[1]));
        Assert.False(await PostgresRestrictedRoleDatabase.RoleExistsAsync(owner));
        Assert.False(await PostgresRestrictedRoleDatabase.RoleExistsAsync(runtime));
    }

    // FORCE is what subjects the table owner to the policy; the runtime role is not the owner, so test it directly.
    [PostgresFact]
    public async Task OwnerRole_ForcedRowSecurity_AppliesPolicyToTableOwner()
    {
        await using var database = await CreateSeededAsync();
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, transaction, $"SET LOCAL ROLE {database.OwnerRole}");

        Assert.Empty(await TitlesAsync(connection, transaction));
        await ScalarAsync(connection, transaction, $"SELECT set_config('{ScopeSetting}', @tenant, true)", ("tenant", _a.ToString()));
        Assert.Equal(["A child", "A only", "A root"], await TitlesAsync(connection, transaction));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScopedTransaction_DirectSqlAndSharedIds_SeeOnlyScopedTenant(bool scopeA)
    {
        await using var database = await CreateSeededAsync();
        var (tenant, label, foreignOnly) = scopeA ? (_a, "A", _onlyB) : (_b, "B", _onlyA);
        await using var connection = await database.CreateRuntimeDataSource().OpenConnectionAsync();
        await using var transaction = await BeginScopedAsync(connection, tenant);

        Assert.Equal([$"{label} child", $"{label} only", $"{label} root"], await TitlesAsync(connection, transaction));
        Assert.Equal([$"{label} root"], await TitlesAsync(connection, transaction,
            "SELECT title FROM app.documents WHERE id = @id", ("id", _root)));
        Assert.Empty(await TitlesAsync(connection, transaction,
            "SELECT title FROM app.documents WHERE id = @id", ("id", foreignOnly)));
        Assert.Equal([$"{label} root"], await TitlesAsync(connection, transaction, """
            SELECT p.title FROM app.documents c JOIN app.documents p ON p.id = c.parent_id
            """));
        Assert.Equal(1L, await ScalarAsync(connection, transaction, "SELECT count(DISTINCT tenant_id) FROM app.documents"));
        Assert.Equal(tenant, await ScalarAsync(connection, transaction, "SELECT id FROM app.tenants"));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScopedTransaction_ForeignWrites_AreRejectedWithoutExistenceOracle(bool scopeA)
    {
        await using var database = await CreateSeededAsync();
        var (tenant, foreign, own, foreignOnly) = scopeA ? (_a, _b, _onlyA, _onlyB) : (_b, _a, _onlyB, _onlyA);
        var dataSource = database.CreateRuntimeDataSource();
        const string insert = "INSERT INTO app.documents (tenant_id, id, parent_id, title) VALUES (@tenant, @id, @parent, 'x')";

        var existingForeign = await RejectInScopeAsync(dataSource, tenant, insert,
            ("tenant", foreign), ("id", foreignOnly), ("parent", DBNull.Value));
        var unknownForeign = await RejectInScopeAsync(dataSource, tenant, insert,
            ("tenant", foreign), ("id", Guid.NewGuid()), ("parent", DBNull.Value));
        var upsert = await RejectInScopeAsync(dataSource, tenant, insert + " ON CONFLICT (tenant_id, id) DO UPDATE SET title = 'x'",
            ("tenant", foreign), ("id", _root), ("parent", DBNull.Value));
        var moveTenant = await RejectInScopeAsync(dataSource, tenant,
            "UPDATE app.documents SET tenant_id = @tenant WHERE id = @id", ("tenant", foreign), ("id", own));
        foreach (var error in new[] { existingForeign, unknownForeign, upsert, moveTenant })
        {
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
            Assert.Equal(existingForeign.MessageText, error.MessageText);
        }

        var foreignParent = await RejectInScopeAsync(dataSource, tenant,
            "UPDATE app.documents SET parent_id = @parent WHERE id = @id", ("parent", foreignOnly), ("id", own));
        var unknownParent = await RejectInScopeAsync(dataSource, tenant,
            "UPDATE app.documents SET parent_id = @parent WHERE id = @id", ("parent", Guid.NewGuid()), ("id", own));
        var insertForeignParent = await RejectInScopeAsync(dataSource, tenant, insert,
            ("tenant", tenant), ("id", Guid.NewGuid()), ("parent", foreignOnly));
        foreach (var error in new[] { foreignParent, unknownParent, insertForeignParent })
        {
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
            Assert.Equal("documents_parent_fk", error.ConstraintName);
        }

        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var transaction = await BeginScopedAsync(connection, tenant))
        {
            Assert.Equal(0, await ExecuteAsync(connection, transaction,
                "UPDATE app.documents SET title = 'x' WHERE id = @id", ("id", foreignOnly)));
            Assert.Equal(0, await ExecuteAsync(connection, transaction,
                "DELETE FROM app.documents WHERE id = @id", ("id", foreignOnly)));
            await transaction.CommitAsync();
        }

        Assert.Equal(SeedRows(), await CommittedRowsAsync(database));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MixedWorkspaceInsert_RejectsEntireStatement(bool scopeA)
    {
        await using var database = await CreateSeededAsync();
        var (tenant, foreign) = scopeA ? (_a, _b) : (_b, _a);
        var error = await RejectInScopeAsync(database.CreateRuntimeDataSource(), tenant, """
            INSERT INTO app.documents (tenant_id, id, title)
            VALUES (@own, @id, 'permitted'), (@foreign, @id, 'forbidden')
            """, ("own", tenant), ("foreign", foreign), ("id", Guid.NewGuid()));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        Assert.Equal(SeedRows(), await CommittedRowsAsync(database));
    }

    [PostgresFact]
    public async Task BinaryCopyIntoProtectedTable_IsRejectedEvenWithValidScope()
    {
        await using var database = await CreateSeededAsync();
        await using var connection = await database.CreateRuntimeDataSource().OpenConnectionAsync();
        await using var transaction = await BeginScopedAsync(connection, _a);

        var error = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var importer = await connection.BeginBinaryImportAsync(
                "COPY app.documents (tenant_id, id, title) FROM STDIN (FORMAT BINARY)");
            await importer.StartRowAsync();
            await importer.WriteAsync(_a);
            await importer.WriteAsync(Guid.NewGuid());
            await importer.WriteAsync("own");
            await importer.CompleteAsync();
        });

        Assert.Equal(PostgresErrorCodes.FeatureNotSupported, error.SqlState);
        await transaction.RollbackAsync();
        Assert.Equal(SeedRows(), await CommittedRowsAsync(database));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScopedTransaction_BulkUpdateAndDeleteWithoutPredicate_AffectOnlyScopedTenant(bool scopeA)
    {
        await using var database = await CreateSeededAsync();
        var (tenant, foreign) = scopeA ? (_a, _b) : (_b, _a);
        var dataSource = database.CreateRuntimeDataSource();

        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var transaction = await BeginScopedAsync(connection, tenant))
        {
            Assert.Equal(3, await ExecuteAsync(connection, transaction, "UPDATE app.documents SET title = title || ' edited'"));
            await transaction.CommitAsync();
        }
        var edited = await CommittedRowsAsync(database);
        Assert.All(edited.Where(r => r.TenantId == tenant), r => Assert.EndsWith(" edited", r.Title));
        Assert.Equal(SeedRows().Where(r => r.TenantId == foreign), edited.Where(r => r.TenantId == foreign));

        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var transaction = await BeginScopedAsync(connection, tenant))
        {
            Assert.Equal(3, await ExecuteAsync(connection, transaction, "DELETE FROM app.documents"));
            await transaction.CommitAsync();
        }
        Assert.Equal(SeedRows().Where(r => r.TenantId == foreign), await CommittedRowsAsync(database));
    }

    [PostgresFact]
    public async Task MissingOrInvalidScope_DeniesReadsAndWrites_OrFailsClosed()
    {
        await using var database = await CreateSeededAsync();
        var dataSource = database.CreateRuntimeDataSource();

        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            Assert.Empty(await TitlesAsync(connection, null));
            Assert.Null(await ScalarAsync(connection, null, "SELECT id FROM app.tenants"));
            Assert.Equal(0, await ExecuteAsync(connection, null, "UPDATE app.documents SET title = 'x'"));
            Assert.Equal(0, await ExecuteAsync(connection, null, "DELETE FROM app.documents"));
            var insert = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, null,
                "INSERT INTO app.documents (tenant_id, id, title) VALUES (@tenant, @id, 'x')", ("tenant", _a), ("id", Guid.NewGuid())));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, insert.SqlState);

            // A local setting outside an explicit transaction lasts only for its own implicit transaction.
            await ScalarAsync(connection, null, $"SELECT set_config('{ScopeSetting}', @tenant, true)", ("tenant", _a.ToString()));
            Assert.Equal(string.Empty, await ScalarAsync(connection, null, $"SELECT current_setting('{ScopeSetting}', true)"));
            Assert.Empty(await TitlesAsync(connection, null));
        }

        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await ScalarAsync(connection, transaction, $"SELECT set_config('{ScopeSetting}', '', true)");
            Assert.Empty(await TitlesAsync(connection, transaction));
        }

        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await ScalarAsync(connection, transaction, $"SELECT set_config('{ScopeSetting}', 'not-a-workspace', true)");
            var malformed = await Assert.ThrowsAsync<PostgresException>(() => TitlesAsync(connection, transaction));
            Assert.Equal(PostgresErrorCodes.InvalidTextRepresentation, malformed.SqlState);
        }

        Assert.Equal(SeedRows(), await CommittedRowsAsync(database));
    }

    // Run with and without Npgsql's reset on return, so a pass cannot come from the pool reset alone.
    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PooledConnection_TransactionLocalScope_EndsWithCommitRollbackAndRetry(bool noResetOnClose)
    {
        await using var database = await CreateSeededAsync();
        var dataSource = database.CreateRuntimeDataSource(b => b.NoResetOnClose = noResetOnClose);
        int pid;

        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            pid = connection.ProcessID;
            await using (var transaction = await BeginScopedAsync(connection, _a))
            {
                Assert.Equal(["A child", "A only", "A root"], await TitlesAsync(connection, transaction));
                await transaction.CommitAsync();
            }
            Assert.Equal(string.Empty, await ScalarAsync(connection, null, $"SELECT current_setting('{ScopeSetting}', true)"));
            Assert.Empty(await TitlesAsync(connection, null));
        }

        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            Assert.Equal(pid, await BackendPidAsync(connection));
            Assert.Empty(await TitlesAsync(connection, null));
            await using (var transaction = await BeginScopedAsync(connection, _b))
            {
                Assert.Equal(["B child", "B only", "B root"], await TitlesAsync(connection, transaction));
                await transaction.RollbackAsync();
            }
            Assert.Empty(await TitlesAsync(connection, null));

            // First attempt fails under A and aborts; a retry that forgets to set scope sees nothing.
            await using (var transaction = await BeginScopedAsync(connection, _a))
            {
                await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, transaction,
                    "INSERT INTO app.documents (tenant_id, id, title) VALUES (@tenant, @id, 'x')", ("tenant", _b), ("id", Guid.NewGuid())));
                await transaction.RollbackAsync();
            }
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                Assert.Empty(await TitlesAsync(connection, transaction));
                await transaction.RollbackAsync();
            }
            await using (var transaction = await BeginScopedAsync(connection, _b))
            {
                Assert.Equal(["B child", "B only", "B root"], await TitlesAsync(connection, transaction));
                await transaction.CommitAsync();
            }
        }

        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            Assert.Equal(pid, await BackendPidAsync(connection));
            Assert.Empty(await TitlesAsync(connection, null));
        }
    }

    // Negative control: this is why scope must be transaction-local rather than a session setting.
    [PostgresFact]
    public async Task PooledConnection_SessionLevelScope_SurvivesCheckoutWhenResetIsDisabled()
    {
        await using var database = await CreateSeededAsync();
        var dataSource = database.CreateRuntimeDataSource(b => b.NoResetOnClose = true);
        int pid;

        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            pid = connection.ProcessID;
            await ScalarAsync(connection, null, $"SELECT set_config('{ScopeSetting}', @tenant, false)", ("tenant", _a.ToString()));
        }

        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            Assert.Equal(pid, await BackendPidAsync(connection));
            Assert.Equal(["A child", "A only", "A root"], await TitlesAsync(connection, null));
        }
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparedGenericPlan_ReusedAcrossTenantsRollbackRetryAndMissingScope_ReturnsOnlyCurrentScope(bool noResetOnClose)
    {
        await using var database = await CreateSeededAsync();
        var dataSource = database.CreateRuntimeDataSource(b =>
        {
            b.Options = "-c plan_cache_mode=force_generic_plan";
            b.NoResetOnClose = noResetOnClose;
        });
        const string probe = "SELECT title AS rls_probe FROM app.documents WHERE id = ANY(@ids) ORDER BY title COLLATE \"C\"";
        Guid[] ids = [_root, _child, _onlyA, _onlyB];
        string[] expectA = ["A child", "A only", "A root"];
        string[] expectB = ["B child", "B only", "B root"];
        int? pid = null;

        async Task<List<string>> RunProbeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            await using var command = new NpgsqlCommand(probe, connection, transaction);
            command.Parameters.AddWithValue("ids", ids);
            await command.PrepareAsync();
            Assert.True(command.IsPrepared);
            return await ReadTitlesAsync(command);
        }

        async Task CheckoutAsync(Func<NpgsqlConnection, Task> body)
        {
            await using var connection = await dataSource.OpenConnectionAsync();
            pid ??= connection.ProcessID;
            Assert.Equal(pid, await BackendPidAsync(connection));
            await body(connection);
        }

        await CheckoutAsync(async connection =>
        {
            await using var transaction = await BeginScopedAsync(connection, _a);
            Assert.Equal(expectA, await RunProbeAsync(connection, transaction));
            await transaction.CommitAsync();
        });
        await CheckoutAsync(async connection =>
        {
            await using var transaction = await BeginScopedAsync(connection, _b);
            Assert.Equal(expectB, await RunProbeAsync(connection, transaction));
            await transaction.RollbackAsync();
        });
        await CheckoutAsync(async connection =>
        {
            await using var transaction = await BeginScopedAsync(connection, null);
            Assert.Empty(await RunProbeAsync(connection, transaction));
            await transaction.RollbackAsync();
        });
        await CheckoutAsync(async connection =>
        {
            await using (var failed = await BeginScopedAsync(connection, _a))
            {
                Assert.Equal(expectA, await RunProbeAsync(connection, failed));
                await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, failed, "SELECT 1 / 0"));
                await failed.RollbackAsync();
            }
            await using var retry = await BeginScopedAsync(connection, _b);
            Assert.Equal(expectB, await RunProbeAsync(connection, retry));
            await retry.CommitAsync();
        });
        await CheckoutAsync(async connection =>
        {
            await using var command = new NpgsqlCommand("""
                SELECT count(*), sum(generic_plans), sum(custom_plans)
                FROM pg_prepared_statements WHERE statement LIKE '%rls_probe%'
                """, connection);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1L, reader.GetInt64(0));
            Assert.Equal(5m, reader.GetDecimal(1));
            Assert.Equal(0m, reader.GetDecimal(2));
        });
    }

    [PostgresFact]
    public async Task CancelledCommand_OnPooledConnection_LeavesNoScopeForNextCheckout()
    {
        await using var database = await CreateSeededAsync();
        var dataSource = database.CreateRuntimeDataSource();
        int pid;

        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            pid = connection.ProcessID;
            await using var transaction = await BeginScopedAsync(connection, _a);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            await using var command = new NpgsqlCommand("SELECT pg_sleep(30)", connection, transaction);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => command.ExecuteNonQueryAsync(cancellation.Token));
            await transaction.RollbackAsync();
        }

        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            Assert.Equal(pid, await BackendPidAsync(connection));
            Assert.Empty(await TitlesAsync(connection, null));
            await using var transaction = await BeginScopedAsync(connection, _b);
            Assert.Equal(["B child", "B only", "B root"], await TitlesAsync(connection, transaction));
        }
    }

    private async Task<PostgresRestrictedRoleDatabase> CreateSeededAsync()
    {
        var database = await PostgresRestrictedRoleDatabase.CreateAsync(Schema);
        try
        {
            await using var connection = new NpgsqlConnection(database.AdminConnectionString);
            await connection.OpenAsync();
            await ExecuteAsync(connection, null, "INSERT INTO app.tenants (id) VALUES (@a), (@b)", ("a", _a), ("b", _b));
            foreach (var row in SeedRows().OrderBy(r => r.ParentId is not null))
            {
                await ExecuteAsync(connection, null,
                    "INSERT INTO app.documents (tenant_id, id, parent_id, title) VALUES (@tenant, @id, @parent, @title)",
                    ("tenant", row.TenantId), ("id", row.Id), ("parent", (object?)row.ParentId ?? DBNull.Value), ("title", row.Title));
            }
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    // Both workspaces share the root and child IDs and carry distinct sentinel titles.
    private List<Row> SeedRows() => Ordered(
    [
        new(_a, _root, null, "A root"),
        new(_a, _child, _root, "A child"),
        new(_a, _onlyA, null, "A only"),
        new(_b, _root, null, "B root"),
        new(_b, _child, _root, "B child"),
        new(_b, _onlyB, null, "B only")
    ]);

    private List<Row> Ordered(IEnumerable<Row> rows) =>
        [.. rows.OrderBy(r => r.TenantId == _a ? 0 : 1).ThenBy(r => r.Title, StringComparer.Ordinal)];

    private async Task<List<Row>> CommittedRowsAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT tenant_id, id, parent_id, title FROM app.documents", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<Row>();
        while (await reader.ReadAsync())
        {
            rows.Add(new Row(reader.GetGuid(0), reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetGuid(2), reader.GetString(3)));
        }
        return Ordered(rows);
    }

    private static async Task<NpgsqlTransaction> BeginScopedAsync(NpgsqlConnection connection, Guid? tenant)
    {
        var transaction = await connection.BeginTransactionAsync();
        if (tenant is { } id)
        {
            await ScalarAsync(connection, transaction, $"SELECT set_config('{ScopeSetting}', @tenant, true)", ("tenant", id.ToString()));
        }
        return transaction;
    }

    private static async Task<PostgresException> RejectInScopeAsync(
        NpgsqlDataSource dataSource, Guid tenant, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await BeginScopedAsync(connection, tenant);
        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, transaction, sql, parameters));
        await transaction.RollbackAsync();
        return error;
    }

    private static async Task<int> BackendPidAsync(NpgsqlConnection connection) =>
        await ScalarAsync(connection, null, "SELECT pg_backend_pid()") is int pid
            ? pid
            : throw new InvalidOperationException("pg_backend_pid() returned no integer.");

    private static NpgsqlCommand Command(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, (string Name, object Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
        return command;
    }

    private static async Task<int> ExecuteAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = Command(connection, transaction, sql, parameters);
        return await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = Command(connection, transaction, sql, parameters);
        var value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    private static async Task<List<string>> TitlesAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql = TitlesSql,
        params (string Name, object Value)[] parameters)
    {
        await using var command = Command(connection, transaction, sql, parameters);
        return await ReadTitlesAsync(command);
    }

    private static async Task<List<string>> ReadTitlesAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        var titles = new List<string>();
        while (await reader.ReadAsync())
        {
            titles.Add(reader.GetString(0));
        }
        return titles;
    }
}
