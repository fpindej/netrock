using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// The owner-applied row security artifact (<c>src/backend/database/workspace-directory-row-security.sql</c>) on the
/// application's EF schema. A refused run changes nothing, reapplying preserves the policy definitions,
/// and a hostile session search path cannot bind the policies to other operators.
/// </summary>
public sealed class WorkspaceDirectoryRowSecurityArtifactPostgresTests
{
    private const string LastTable = """auth."WorkspaceRolePermissions" """;

    [PostgresFact]
    public async Task Apply_NotAsOwner_RefusesWithoutChanges()
    {
        await using var database = await WorkspaceDirectorySchema.CreateUnsecuredDatabaseAsync();
        var before = await SnapshotAsync(database);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            WorkspaceDirectorySchema.ApplyRowSecurityAsync(database, role: null));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Apply_MissingTable_RefusesWithoutChanges()
    {
        await using var database = await WorkspaceDirectorySchema.CreateUnsecuredDatabaseAsync();
        await ExecuteAsync(database, $"DROP TABLE {LastTable}");
        var before = await SnapshotAsync(database);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            WorkspaceDirectorySchema.ApplyRowSecurityAsync(database, database.OwnerRole));

        Assert.Equal(PostgresErrorCodes.UndefinedTable, error.SqlState);
        Assert.Contains("WorkspaceRolePermissions", error.MessageText, StringComparison.Ordinal);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Apply_InheritedTable_RefusesWithoutChanges()
    {
        await using var database = await WorkspaceDirectorySchema.CreateUnsecuredDatabaseAsync();
        await ExecuteAsync(database, $"""CREATE TABLE auth.child () INHERITS ({LastTable})""");
        var before = await SnapshotAsync(database);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            WorkspaceDirectorySchema.ApplyRowSecurityAsync(database, database.OwnerRole));

        Assert.Equal(PostgresErrorCodes.ObjectNotInPrerequisiteState, error.SqlState);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Reapply_ChangedManagedPolicy_RestoresOriginalDefinition()
    {
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        var installed = await SnapshotAsync(database);
        await ExecuteAsync(database, $"ALTER POLICY tenant_scope ON {LastTable} USING (true) WITH CHECK (true)");
        Assert.NotEqual(installed, await SnapshotAsync(database));

        await WorkspaceDirectorySchema.ApplyRowSecurityAsync(database, database.OwnerRole);

        Assert.Equal(installed, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Reapply_NameCollision_PreservesExistingProtections()
    {
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        await ExecuteAsync(database, $"""
            DROP POLICY tenant_scope ON {LastTable};
            CREATE POLICY tenant_scope ON {LastTable} AS RESTRICTIVE USING (false);
            COMMENT ON POLICY tenant_scope ON {LastTable} IS 'workspace-directory-row-security v1';
            """);
        await AssertRefusedAsync();

        await ExecuteAsync(database, $"""
            DROP POLICY tenant_scope ON {LastTable};
            CREATE POLICY tenant_scope ON {LastTable} USING (false);
            """);
        await AssertRefusedAsync();
        await ExecuteAsync(database, $"COMMENT ON POLICY tenant_scope ON {LastTable} IS 'workspace-directory-row-security v2'");
        await AssertRefusedAsync();

        async Task AssertRefusedAsync()
        {
            var before = await SnapshotAsync(database);
            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                WorkspaceDirectorySchema.ApplyRowSecurityAsync(database, database.OwnerRole));
            Assert.Equal(PostgresErrorCodes.ObjectNotInPrerequisiteState, error.SqlState);
            Assert.Contains("tenant_scope", error.MessageText, StringComparison.Ordinal);
            Assert.Equal(before, await SnapshotAsync(database));
        }
    }

    [PostgresFact]
    public async Task Apply_UnexpectedPermissivePolicy_RollsBackEverything_ThenRetrySucceedsAndReapplyPreservesDefinitions()
    {
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        await ExecuteAsync(database, $"CREATE POLICY open ON {LastTable} USING (true)");
        var before = await SnapshotAsync(database);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            WorkspaceDirectorySchema.ApplyRowSecurityAsync(database, database.OwnerRole));

        Assert.Equal(PostgresErrorCodes.ObjectNotInPrerequisiteState, error.SqlState);
        Assert.Contains("open on auth.\"WorkspaceRolePermissions\"", error.MessageText, StringComparison.Ordinal);
        Assert.Equal(before, await SnapshotAsync(database));

        // Restrictive policies only narrow access, so the artifact keeps them.
        await ExecuteAsync(database, $"""
            DROP POLICY open ON {LastTable};
            CREATE POLICY narrow ON {LastTable} AS RESTRICTIVE USING (true);
            """);
        await WorkspaceDirectorySchema.ApplyRowSecurityAsync(database, database.OwnerRole);
        await WorkspaceDirectorySchema.AssertForcedAsync(database);
        var applied = await SnapshotAsync(database);
        Assert.Contains(applied, row => row.Contains("narrow/False/*/true", StringComparison.Ordinal));
        Assert.Equal(14, applied.Sum(row => row.Split(';').Length - 1));

        await WorkspaceDirectorySchema.ApplyRowSecurityAsync(database, database.OwnerRole);
        Assert.Equal(applied, await SnapshotAsync(database));

        // The applied policies deny an unscoped runtime read and admit the matching workspace.
        var workspace = Guid.NewGuid();
        await ExecuteAsync(database,
            $"""INSERT INTO auth."Workspaces" ("Id", "Name", "Status") VALUES ('{workspace}', 'A', 'Active')""");
        var runtime = database.CreateRuntimeDataSource();
        await using var connection = await runtime.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal(0L, await ScalarAsync(connection, """SELECT count(*) FROM auth."Workspaces" """));
        await using (var scope = new NpgsqlCommand("SELECT set_config('app.tenant_id', @id, true)", connection))
        {
            scope.Parameters.AddWithValue("id", workspace.ToString());
            await scope.ExecuteNonQueryAsync();
        }
        Assert.Equal(1L, await ScalarAsync(connection, """SELECT count(*) FROM auth."Workspaces" """));
    }

    [PostgresFact]
    public async Task Apply_HostileSearchPath_BindsPoliciesOnlyToCatalogObjects()
    {
        await using var database = await WorkspaceDirectorySchema.CreateUnsecuredDatabaseAsync();
        // An owner-created uuid equality that admits every row, ahead of pg_catalog in the session's search path.
        await ExecuteAsync(database, $"""
            SET ROLE {database.OwnerRole};
            CREATE FUNCTION app.any_uuid(uuid, uuid) RETURNS boolean LANGUAGE sql IMMUTABLE AS 'SELECT true';
            CREATE OPERATOR app.= (LEFTARG = uuid, RIGHTARG = uuid, FUNCTION = app.any_uuid);
            CREATE TABLE app.control ("Id" uuid);
            SET search_path = app, pg_catalog;
            CREATE POLICY control ON app.control USING ("Id" = "Id");
            RESET ROLE;
            """);

        await WorkspaceDirectorySchema.ApplyRowSecurityAsync(database, database.OwnerRole, "app, pg_catalog");

        // The control proves the session would bind the shadow operator; the artifact's policies never do.
        Assert.Equal(1L, await AppDependenciesAsync(database, "app"));
        Assert.Equal(0L, await AppDependenciesAsync(database, "auth"));
        await WorkspaceDirectorySchema.AssertForcedAsync(database);
    }

    /// <summary>Per table: row security flags and every policy with its kind, command, expressions and comment.</summary>
    private static async Task<List<string>> SnapshotAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT pg_catalog.format('%s %s %s %s', c.relname, c.relrowsecurity, c.relforcerowsecurity,
                   coalesce(string_agg(pg_catalog.format('%s/%s/%s/%s/%s/%s;', p.polname,
                       CASE WHEN p.polpermissive THEN 'True' ELSE 'False' END, p.polcmd,
                       pg_get_expr(p.polqual, p.polrelid), pg_get_expr(p.polwithcheck, p.polrelid),
                       obj_description(p.oid, 'pg_policy')), '' ORDER BY p.polname), ''))
            FROM pg_class c LEFT JOIN pg_policy p ON p.polrelid = c.oid
            WHERE c.relnamespace = 'auth'::regnamespace AND c.relname = ANY (@tables)
            GROUP BY c.relname, c.relrowsecurity, c.relforcerowsecurity
            ORDER BY c.relname COLLATE "C"
            """, connection);
        command.Parameters.AddWithValue("tables", WorkspaceDirectorySchema.Tables);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }
        return rows;
    }

    /// <summary>Dependencies of policies on tables in <paramref name="tableSchema"/> on operators or functions in <c>app</c>.</summary>
    private static async Task<long> AppDependenciesAsync(PostgresRestrictedRoleDatabase database, string tableSchema)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FROM pg_depend d
            JOIN pg_policy p ON d.classid = 'pg_policy'::regclass AND d.objid = p.oid
            JOIN pg_class c ON c.oid = p.polrelid
            LEFT JOIN pg_operator o ON d.refclassid = 'pg_operator'::regclass AND o.oid = d.refobjid
            LEFT JOIN pg_proc f ON d.refclassid = 'pg_proc'::regclass AND f.oid = d.refobjid
            WHERE c.relnamespace = @schema::regnamespace
              AND coalesce(o.oprnamespace, f.pronamespace) = 'app'::regnamespace
            """, connection);
        command.Parameters.AddWithValue("schema", tableSchema);
        return (long)(await command.ExecuteScalarAsync() ?? 0L);
    }

    private static async Task<long> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync() ?? 0L);
    }

    // The superuser connection, standing in for an operator changing the schema around the artifact.
    private static async Task ExecuteAsync(PostgresRestrictedRoleDatabase database, string sql)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
