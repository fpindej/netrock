using Microsoft.EntityFrameworkCore;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Persistence;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// The owner-applied workspace invitation artifact (<c>src/backend/database/workspace-invitation-row-security.sql</c>)
/// and its runtime contract (<c>verify-workspace-invitations.sql</c>). A refused installation changes nothing,
/// reapplying restores the managed policies, and startup refuses any grant, ownership, index, foreign key or policy that
/// would widen access to pending invitations.
/// </summary>
public sealed class WorkspaceInvitationArtifactPostgresTests
{
    private const string Table = WorkspaceDirectorySchema.InvitationTable;

    [PostgresFact]
    public async Task Apply_NotAsOwner_RefusesWithoutChanges()
    {
        await using var database = await WorkspaceDirectorySchema.CreateUnsecuredDatabaseAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            WorkspaceDirectorySchema.ApplyInvitationRowSecurityAsync(database, role: null));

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
            WorkspaceDirectorySchema.ApplyInvitationRowSecurityAsync(database, database.OwnerRole));

        Assert.Equal(PostgresErrorCodes.ObjectNotInPrerequisiteState, error.SqlState);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Apply_UnexpectedRestrictivePolicy_RefusesWithoutChanges()
    {
        // The installer refuses what the runtime verifier refuses, so a restrictive policy never survives installation.
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        await ExecuteAsync(database, $"CREATE POLICY narrow ON {Table} AS RESTRICTIVE USING (false)");
        var before = await SnapshotAsync(database);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            WorkspaceDirectorySchema.ApplyInvitationRowSecurityAsync(database, database.OwnerRole));

        Assert.Equal(PostgresErrorCodes.ObjectNotInPrerequisiteState, error.SqlState);
        Assert.Contains("restrictive policy", error.MessageText, StringComparison.Ordinal);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Apply_ManagedNameFromAnotherVersion_RefusesWithoutChanges()
    {
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        await ExecuteAsync(database, $"COMMENT ON POLICY tenant_read ON {Table} IS 'workspace-invitation-row-security v2'");
        var before = await SnapshotAsync(database);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            WorkspaceDirectorySchema.ApplyInvitationRowSecurityAsync(database, database.OwnerRole));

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

        await WorkspaceDirectorySchema.ApplyInvitationRowSecurityAsync(database, database.OwnerRole);

        Assert.Equal(installed, await SnapshotAsync(database));
        await WorkspaceDirectorySchema.AssertInvitationsForcedAsync(database);
        await WorkspaceDirectorySchema.VerifyRuntimeAsync(database);
    }

    [PostgresTheory]
    [InlineData($"ALTER TABLE {Table} NO FORCE ROW LEVEL SECURITY")]
    [InlineData($"ALTER TABLE {Table} DISABLE ROW LEVEL SECURITY")]
    [InlineData($"GRANT TRUNCATE ON {Table} TO {{runtime}}")]
    [InlineData($"GRANT REFERENCES ON {Table} TO {{runtime}}")]
    [InlineData($"GRANT TRIGGER ON {Table} TO {{runtime}}")]
    [InlineData($$"""GRANT SELECT ("NormalizedEmail") ON {{Table}} TO PUBLIC""")]
    [InlineData($$"""GRANT UPDATE ("RoleId") ON {{Table}} TO {runtime}""")]
    [InlineData($"GRANT SELECT ON {Table} TO PUBLIC")]
    [InlineData($"GRANT INSERT ON {Table} TO {{runtime}} WITH GRANT OPTION")]
    [InlineData($"REVOKE UPDATE ON {Table} FROM {{runtime}}")]
    [InlineData($"ALTER TABLE {Table} OWNER TO {{runtime}}")]
    [InlineData($"ALTER TABLE {Table} OWNER TO CURRENT_USER")]
    public Task UnsafeTable_Refused(string sql) => RejectAsync(sql, "Unsafe workspace invitation");

    [PostgresTheory]
    [InlineData("""DROP INDEX auth."IX_WorkspaceInvitations_Id" """)]
    [InlineData("""DROP INDEX auth."IX_WorkspaceInvitations_TenantId_NormalizedEmail" """)]
    [InlineData("""ALTER TABLE auth."WorkspaceInvitations" DROP CONSTRAINT "FK_WorkspaceInvitations_Inviter" """)]
    [InlineData("""ALTER TABLE auth."WorkspaceInvitations" DROP CONSTRAINT "FK_WorkspaceInvitations_Role" """)]
    [InlineData("""
        ALTER TABLE auth."WorkspaceInvitations" DROP CONSTRAINT "FK_WorkspaceInvitations_Recipient",
            ADD CONSTRAINT "FK_WorkspaceInvitations_Recipient" FOREIGN KEY ("RecipientUserId")
            REFERENCES auth."Users" ("Id") ON DELETE CASCADE
        """)]
    public Task MissingSafeguard_Refused(string sql) => RejectAsync(sql, "Missing workspace invitation safeguards");

    [PostgresTheory]
    [InlineData($"ALTER POLICY tenant_read ON {Table} USING (true)")]
    [InlineData($"ALTER POLICY tenant_lock ON {Table} WITH CHECK (true)")]
    [InlineData($"ALTER POLICY owner_issue ON {Table} WITH CHECK (true)")]
    [InlineData($$"""ALTER POLICY account_read ON {{Table}} USING ("RecipientUserId" IS NOT NULL)""")]
    [InlineData($"ALTER POLICY tenant_remove ON {Table} TO {{runtime}}")]
    [InlineData($"DROP POLICY tenant_remove ON {Table}")]
    [InlineData($"COMMENT ON POLICY account_read ON {Table} IS 'v2'")]
    [InlineData($"CREATE POLICY rewrite ON {Table} FOR UPDATE USING (true)")]
    [InlineData($"CREATE POLICY narrow ON {Table} AS RESTRICTIVE USING (false)")]
    public Task ChangedPolicy_Refused(string sql) => RejectAsync(sql, "workspace invitation policies");

    [PostgresFact]
    public async Task Verify_ScopedConnection_Refused()
    {
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.VerifyRuntimeAsync(database,
            $"SELECT set_config('app.invitation', '{Guid.NewGuid()}', false)"));

        Assert.Contains("unscoped connection", error.MessageText, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Startup_MissingInvitationTable_Refused()
    {
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        var runtime = database.CreateRuntimeDataSource(builder => builder.SearchPath = PostgresRestrictedRoleDatabase.Schema);
        await using var db = new MyProjectDbContext(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(runtime).EnableServiceProviderCaching(false).Options);
        await WorkspaceDirectorySchema.InstallPendingAsync(database);
        await RuntimeDatabaseVerifier.VerifyAsync(db, false, CancellationToken.None);
        await ExecuteAsync(database, $"DROP TABLE {Table}");

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            RuntimeDatabaseVerifier.VerifyAsync(db, false, CancellationToken.None));

        Assert.Equal(PostgresErrorCodes.UndefinedTable, error.SqlState);
    }

    private static async Task RejectAsync(string sql, string expected)
    {
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        await ExecuteAsync(database, sql.Replace("{runtime}", database.RuntimeRole, StringComparison.Ordinal));

        var error = await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.VerifyRuntimeAsync(database));
        Assert.Contains(expected, error.MessageText, StringComparison.Ordinal);
    }

    /// <summary>Row security flags and every policy on the invitation table, with its definition and marker.</summary>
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
            ?? throw new InvalidOperationException("The invitation table is missing.");
    }

    private static async Task ExecuteAsync(PostgresRestrictedRoleDatabase database, string sql)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
