using Microsoft.EntityFrameworkCore;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Persistence;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// The owner-applied workspace audit artifact (<c>src/backend/database/workspace-audit-row-security.sql</c>) and its
/// runtime contract (<c>verify-workspace-audit.sql</c>). A refused installation changes nothing, reapplying restores
/// the managed policies, and startup refuses any grant, ownership or policy that would let the runtime login change,
/// remove or widen receipts.
/// </summary>
public sealed class WorkspaceAuditArtifactPostgresTests
{
    private const string Table = WorkspaceDirectorySchema.AuditTable;

    [PostgresFact]
    public async Task Apply_NotAsOwner_RefusesWithoutChanges()
    {
        await using var database = await WorkspaceDirectorySchema.CreateUnsecuredDatabaseAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            WorkspaceDirectorySchema.ApplyAuditRowSecurityAsync(database, role: null));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        Assert.Equal("false false 0", await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Apply_UnexpectedPermissivePolicy_RefusesWithoutChanges()
    {
        await using var database = await WorkspaceDirectorySchema.CreateUnsecuredDatabaseAsync();
        await ExecuteAsync(database, $"CREATE POLICY open ON {Table} USING (true)");
        var before = await SnapshotAsync(database);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            WorkspaceDirectorySchema.ApplyAuditRowSecurityAsync(database, database.OwnerRole));

        Assert.Equal(PostgresErrorCodes.ObjectNotInPrerequisiteState, error.SqlState);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Reapply_ChangedManagedPolicy_RestoresOriginalDefinition()
    {
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        var installed = await SnapshotAsync(database);
        await ExecuteAsync(database, $"ALTER POLICY tenant_read ON {Table} USING (true)");
        Assert.NotEqual(installed, await SnapshotAsync(database));

        await WorkspaceDirectorySchema.ApplyAuditRowSecurityAsync(database, database.OwnerRole);

        Assert.Equal(installed, await SnapshotAsync(database));
        await WorkspaceDirectorySchema.AssertAuditForcedAsync(database);
        await WorkspaceDirectorySchema.VerifyRuntimeAsync(database);
    }

    [PostgresTheory]
    [InlineData($"ALTER TABLE {Table} NO FORCE ROW LEVEL SECURITY")]
    [InlineData($"ALTER TABLE {Table} DISABLE ROW LEVEL SECURITY")]
    [InlineData($"GRANT UPDATE ON {Table} TO {{runtime}}")]
    [InlineData($"GRANT DELETE ON {Table} TO {{runtime}}")]
    [InlineData($"GRANT TRUNCATE ON {Table} TO {{runtime}}")]
    [InlineData($"GRANT REFERENCES ON {Table} TO {{runtime}}")]
    [InlineData($$"""GRANT UPDATE ("Action") ON {{Table}} TO {runtime}""")]
    [InlineData($$"""GRANT SELECT ("Action") ON {{Table}} TO PUBLIC""")]
    [InlineData($"GRANT SELECT ON {Table} TO PUBLIC")]
    [InlineData($"GRANT INSERT ON {Table} TO {{runtime}} WITH GRANT OPTION")]
    [InlineData($"REVOKE INSERT ON {Table} FROM {{runtime}}")]
    [InlineData($"ALTER TABLE {Table} OWNER TO {{runtime}}")]
    [InlineData($"ALTER TABLE {Table} OWNER TO CURRENT_USER")]
    public Task UnsafeReceipts_Refused(string sql) => RejectAsync(sql, "Unsafe workspace audit");

    [PostgresTheory]
    [InlineData($"ALTER POLICY tenant_read ON {Table} USING (true)")]
    [InlineData($"ALTER POLICY tenant_append ON {Table} WITH CHECK (true)")]
    [InlineData($"ALTER POLICY tenant_read ON {Table} TO {{runtime}}")]
    [InlineData($"DROP POLICY tenant_append ON {Table}")]
    [InlineData($"COMMENT ON POLICY tenant_read ON {Table} IS 'v2'")]
    [InlineData($"CREATE POLICY rewrite ON {Table} FOR UPDATE USING (true)")]
    [InlineData($$"""CREATE POLICY account_read ON {{Table}} FOR SELECT USING ("TenantId" IS NOT NULL)""")]
    public Task ChangedPolicy_Refused(string sql) => RejectAsync(sql, "workspace audit policies");

    [PostgresFact]
    public async Task ExtraRestriction_Accepted_ButMissingTableRefused()
    {
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        await ExecuteAsync(database, $"CREATE POLICY narrow ON {Table} AS RESTRICTIVE USING (false)");
        await WorkspaceDirectorySchema.VerifyRuntimeAsync(database);

        // CASCADE drops only the owner transfer foreign key that references the receipts.
        await ExecuteAsync(database, $"DROP TABLE {Table} CASCADE");
        var error = await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.VerifyRuntimeAsync(database));
        Assert.Equal(PostgresErrorCodes.RaiseException, error.SqlState);
        Assert.Contains("owner offer safeguards", error.MessageText);
    }

    [PostgresFact]
    public async Task Startup_UpdatableReceipts_Refused()
    {
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        var runtime = database.CreateRuntimeDataSource(builder => builder.SearchPath = PostgresRestrictedRoleDatabase.Schema);
        await using var db = new MyProjectDbContext(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(runtime).EnableServiceProviderCaching(false).Options);
        await WorkspaceDirectorySchema.InstallPendingAsync(database);
        await RuntimeDatabaseVerifier.VerifyAsync(db, false, CancellationToken.None);
        await ExecuteAsync(database, $"GRANT UPDATE ON {Table} TO {database.RuntimeRole}");

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            RuntimeDatabaseVerifier.VerifyAsync(db, false, CancellationToken.None));

        Assert.Contains("Unsafe workspace audit", error.MessageText, StringComparison.Ordinal);
    }

    private static async Task RejectAsync(string sql, string expected)
    {
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        await ExecuteAsync(database, sql.Replace("{runtime}", database.RuntimeRole, StringComparison.Ordinal));

        var error = await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.VerifyRuntimeAsync(database));
        Assert.Contains(expected, error.MessageText, StringComparison.Ordinal);
    }

    /// <summary>Row security flags and every policy on the receipt table, with its definition and marker.</summary>
    private static async Task<string> SnapshotAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT concat_ws(' ', c.relrowsecurity::text, c.relforcerowsecurity::text, count(p.oid)::text,
                string_agg(concat_ws('|', p.polname, p.polcmd, p.polpermissive, pg_get_expr(p.polqual, p.polrelid),
                    pg_get_expr(p.polwithcheck, p.polrelid), obj_description(p.oid, 'pg_policy')), ';' ORDER BY p.polname)
                    FILTER (WHERE p.oid IS NOT NULL))
            FROM pg_class c LEFT JOIN pg_policy p ON p.polrelid = c.oid
            WHERE c.oid = '{Table.Trim()}'::regclass
            GROUP BY c.relrowsecurity, c.relforcerowsecurity
            """, connection);
        return await command.ExecuteScalarAsync() as string
            ?? throw new InvalidOperationException("The receipt table is missing.");
    }

    private static async Task ExecuteAsync(PostgresRestrictedRoleDatabase database, string sql)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
