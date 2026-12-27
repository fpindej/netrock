using Microsoft.EntityFrameworkCore;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Persistence;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>Verify the installed directory contract over a direct runtime connection, without repairing drift.</summary>
public sealed class WorkspaceDirectoryVerificationPostgresTests
{
    [PostgresFact]
    public async Task Startup_RequiresTheInstalledMigrationHistoryAndOnlyChecksJobStorageWhenEnabled()
    {
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        var runtime = database.CreateRuntimeDataSource(builder => builder.SearchPath = PostgresRestrictedRoleDatabase.Schema);
        await using var db = new MyProjectDbContext(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(runtime).EnableServiceProviderCaching(false).Options);

        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RuntimeDatabaseVerifier.VerifyAsync(db, false, CancellationToken.None));
        Assert.Contains("Workspace installation missing", missing.Message);
        await WorkspaceDirectorySchema.InstallPendingAsync(database);
        await RuntimeDatabaseVerifier.VerifyAsync(db, false, CancellationToken.None);
        var missingJobs = await Assert.ThrowsAsync<PostgresException>(() =>
            RuntimeDatabaseVerifier.VerifyAsync(db, true, CancellationToken.None));
        Assert.Equal(PostgresErrorCodes.UndefinedTable, missingJobs.SqlState);

        if (db.Database.GetMigrations().Any())
        {
            // Only initialized projects have a migrations assembly and a real history table.
            await ModifyAsync(database,
                """INSERT INTO app."__EFMigrationsHistory" VALUES ('99999999999999_Unknown', '10.0.0')""");
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RuntimeDatabaseVerifier.VerifyAsync(db, false, CancellationToken.None));

            await ModifyAsync(database, """DELETE FROM app."__EFMigrationsHistory" """);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RuntimeDatabaseVerifier.VerifyAsync(db, false, CancellationToken.None));
        }
    }

    [PostgresTheory]
    [InlineData("""ALTER TABLE auth."WorkspaceRoleAssignments" DROP CONSTRAINT "FK_WorkspaceRoleAssignments_Role" """)]
    [InlineData("""ALTER TABLE auth."WorkspaceRoleAssignments" DROP CONSTRAINT "FK_WorkspaceRoleAssignments_WorkspaceMemberships_TenantId_Memb~" """)]
    [InlineData("""DROP INDEX auth."IX_WorkspaceOwnerOffers_Id" """)]
    [InlineData("""ALTER TABLE auth."WorkspaceOwnerOffers" ALTER COLUMN "WorkspaceAuditId" DROP EXPRESSION""")]
    [InlineData("""ALTER TABLE auth."WorkspaceOwnerOffers" ALTER COLUMN "PlatformAuditId" DROP EXPRESSION""")]
    [InlineData("""ALTER TABLE auth."WorkspaceOwnerOffers" DROP CONSTRAINT "CK_WorkspaceOwnerOffer_Transfer" """)]
    public Task Startup_RefusesMissingDirectorySafeguards(string drift) =>
        RejectAsync(drift, "Check workspace migrations");

    [PostgresFact]
    public Task Startup_RefusesMissingAuditTarget() =>
        RejectAsync("""ALTER TABLE audit."WorkspaceAuditEvents" DROP COLUMN "TargetId" """, "Unsafe workspace audit");

    [PostgresTheory]
    [InlineData("""ALTER TABLE auth."WorkspaceInstallation" DROP CONSTRAINT "CK_WorkspaceInstallation_Singleton" """)]
    [InlineData("""ALTER TABLE auth."WorkspaceInstallation" DROP CONSTRAINT "FK_WorkspaceInstallation_Workspaces_DefaultWorkspaceId" """)]
    [InlineData("""ALTER TABLE auth."WorkspaceInstallation" DROP CONSTRAINT "PK_WorkspaceInstallation" """)]
    [InlineData("""ALTER TABLE auth."WorkspaceInstallation" ALTER COLUMN "Multiple" DROP NOT NULL""")]
    [InlineData("""DROP TABLE auth."WorkspaceInstallation" """)]
    [InlineData("""REVOKE SELECT ON auth."WorkspaceInstallation" FROM {runtime}""")]
    [InlineData("""GRANT UPDATE ON auth."WorkspaceInstallation" TO {runtime}""")]
    [InlineData("""GRANT UPDATE ("Multiple") ON auth."WorkspaceInstallation" TO {runtime}""")]
    [InlineData("""GRANT SELECT ON auth."WorkspaceInstallation" TO PUBLIC""")]
    [InlineData("""GRANT UPDATE ON auth."WorkspaceInstallation" TO pg_monitor""")]
    [InlineData("""GRANT INSERT ("Multiple") ON auth."WorkspaceInstallation" TO pg_monitor""")]
    [InlineData("""GRANT SELECT ON auth."WorkspaceInstallation" TO pg_monitor""")]
    [InlineData("""ALTER TABLE auth."WorkspaceInstallation" ENABLE ROW LEVEL SECURITY""")]
    public async Task Startup_RefusesUnsafeInstallationGrantsOrHiddenMode(string drift)
    {
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        await ModifyAsync(database, drift.Replace("{runtime}", database.RuntimeRole, StringComparison.Ordinal));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => WorkspaceDirectorySchema.VerifyRuntimeAsync(database));
        Assert.Contains("workspace installation", error.Message);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Installation_RequiresExactlyOneOwnerManagedSelection(bool multiple)
    {
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        var id = Guid.NewGuid();
        var insert = $"""
            INSERT INTO auth."WorkspaceInstallation" ("Singleton", "DefaultWorkspaceId", "Multiple")
            VALUES (true, '{id}', {multiple})
            """;
        var missing = await Assert.ThrowsAsync<PostgresException>(() => ModifyAsync(database, insert));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, missing.SqlState);
        await ModifyAsync(database, $"""
            INSERT INTO auth."Workspaces" ("Id", "Name", "Status") VALUES ('{id}', 'Example', 'Pending')
            """);
        await ModifyAsync(database, insert);
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => ModifyAsync(database, insert));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
        var second = await Assert.ThrowsAsync<PostgresException>(() =>
            ModifyAsync(database, insert.Replace("(true,", "(false,", StringComparison.Ordinal)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, second.SqlState);
        var deleted = await Assert.ThrowsAsync<PostgresException>(() =>
            ModifyAsync(database, $"""DELETE FROM auth."Workspaces" WHERE "Id" = '{id}'"""));
        Assert.Equal(PostgresErrorCodes.RestrictViolation, deleted.SqlState);

        await using var connection = await database.CreateRuntimeDataSource().OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""UPDATE auth."WorkspaceInstallation" SET "Multiple" = true""", connection);
        var denied = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        await RuntimeDatabaseVerifier.VerifyInstallationAsync(connection, CancellationToken.None);
    }

    [PostgresTheory]
    [InlineData("""ALTER TABLE auth."Workspaces" NO FORCE ROW LEVEL SECURITY""")]
    [InlineData("""ALTER TABLE auth."WorkspaceRoles" DISABLE ROW LEVEL SECURITY""")]
    [InlineData("""REVOKE DELETE ON auth."WorkspaceRoles" FROM {runtime}""")]
    [InlineData("""GRANT TRUNCATE ON auth."WorkspaceRoles" TO {runtime}""")]
    [InlineData("""GRANT SELECT ON auth."WorkspaceRoles" TO PUBLIC""")]
    [InlineData("""GRANT SELECT ("Name") ON auth."WorkspaceRoles" TO PUBLIC""")]
    [InlineData("""GRANT UPDATE ("Name") ON auth."WorkspaceRoles" TO {runtime} WITH GRANT OPTION""")]
    [InlineData("""ALTER TABLE auth."WorkspaceRoles" OWNER TO {runtime}""")]
    [InlineData("""CREATE TABLE auth.child () INHERITS (auth."Workspaces")""")]
    public Task UnsafeDirectory_Refused(string sql) => RejectAsync(sql, "Unsafe directory");

    [PostgresTheory]
    [InlineData("""ALTER POLICY tenant_scope ON auth."WorkspaceRoles" USING (true)""")]
    [InlineData("""ALTER POLICY tenant_scope ON auth."WorkspaceRolePermissions" WITH CHECK (true)""")]
    [InlineData("""ALTER POLICY account_lock ON auth."WorkspaceMemberships" WITH CHECK (true)""")]
    [InlineData("""ALTER POLICY account_member ON auth."Workspaces" TO {runtime}""")]
    [InlineData("""DROP POLICY account_leave ON auth."WorkspaceMemberships" """)]
    [InlineData("""COMMENT ON POLICY tenant_scope ON auth."Workspaces" IS 'v2'""")]
    [InlineData("""CREATE POLICY extra ON auth."WorkspaceRoleAssignments" USING (true)""")]
    [InlineData("""ALTER POLICY platform_catalog ON auth."WorkspaceOwnerOffers" USING (true)""")]
    [InlineData("""DROP POLICY platform_catalog ON auth."Workspaces" """)]
    public Task ChangedPolicy_Refused(string sql) => RejectAsync(sql, "directory policies");

    [PostgresTheory]
    [InlineData("ALTER ROLE {runtime} BYPASSRLS")]
    [InlineData("ALTER ROLE {runtime} INHERIT")]
    [InlineData("ALTER ROLE {runtime} SET row_security = off")]
    [InlineData("GRANT {owner} TO {runtime}")]
    [InlineData("GRANT CREATE ON SCHEMA public TO {runtime}")]
    [InlineData("GRANT CREATE ON DATABASE {database} TO {runtime}")]
    public Task PrivilegedLogin_Refused(string sql) => RejectAsync(sql, "restricted directory runtime login");

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AdminConnection_WithOrWithoutRoleChange_Refused(bool switchRole)
    {
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        if (switchRole)
        {
            await using var setup = new NpgsqlCommand($"SET ROLE {database.RuntimeRole}", connection);
            await setup.ExecuteNonQueryAsync();
        }
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            RuntimeDatabaseVerifier.VerifyDirectoryAsync(connection, CancellationToken.None));
        Assert.Contains("restricted directory runtime login", error.MessageText);
    }

    [PostgresFact]
    public Task DefaultNominationOnLogin_Refused() =>
        RejectAsync("ALTER ROLE {runtime} SET app.owner_offer = 'nominate'", "unscoped connection");

    [PostgresFact]
    public Task DefaultWorkspaceOnLogin_Refused() =>
        RejectAsync("ALTER ROLE {runtime} SET app.tenant_id = 'stale'", "unscoped connection");

    [PostgresFact]
    public async Task MissingTable_Refused()
    {
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        await ModifyAsync(database, """DROP TABLE auth."WorkspaceRolePermissions" """);
        var error = await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.VerifyRuntimeAsync(database));
        Assert.Equal(PostgresErrorCodes.UndefinedTable, error.SqlState);
    }

    [PostgresFact]
    public Task HiddenOwners_Refused() =>
        RejectAsync("""CREATE POLICY narrow ON auth."WorkspaceMemberships" AS RESTRICTIVE USING (NOT "Owner")""",
            "unexpected or changed directory policies");

    [PostgresFact]
    public async Task DifferentSearchPath_Accepted_ButAmbientScopeRefused()
    {
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        await WorkspaceDirectorySchema.VerifyRuntimeAsync(database, "SET search_path = auth, public");
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            WorkspaceDirectorySchema.VerifyRuntimeAsync(database, "SET app.tenant_id = 'stale'"));
        Assert.Contains("unscoped connection", error.MessageText);
    }

    private static async Task RejectAsync(string sql, string expected)
    {
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        await ModifyAsync(database, sql.Replace("{runtime}", database.RuntimeRole, StringComparison.Ordinal)
            .Replace("{owner}", database.OwnerRole, StringComparison.Ordinal)
            .Replace("{database}", database.DatabaseName, StringComparison.Ordinal));

        var error = await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.VerifyRuntimeAsync(database));
        Assert.Contains(expected, error.MessageText);
    }

    private static async Task ModifyAsync(PostgresRestrictedRoleDatabase database, string sql)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
