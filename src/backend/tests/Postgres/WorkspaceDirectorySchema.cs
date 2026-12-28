using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MyProject.Infrastructure.Persistence;
using Npgsql;

namespace MyProject.Tests.Postgres;

/// <summary>
/// The application's EF schema with the owner-applied row security artifacts
/// (<c>src/backend/database/workspace-directory-row-security.sql</c> on the workspace directory tables and
/// <c>workspace-audit-row-security.sql</c> on the workspace receipts and <c>workspace-invitation-row-security.sql</c> on
/// pending invitations), shared by the component and API test projects.
/// The owner preparation command embeds the same artifacts.
/// </summary>
internal static class WorkspaceDirectorySchema
{
    /// <summary>The exact row security artifact, copied next to the test assembly.</summary>
    private static readonly Lazy<string> RowSecuritySql = new(() => ReadArtifact("workspace-directory-row-security.sql"));

    private static readonly Lazy<string> PolicyRowSecuritySql = new(() => ReadArtifact("assistant-workspace-policy-row-security.sql"));
    private static readonly Lazy<string> FundingRowSecuritySql = new(() => ReadArtifact("assistant-funding-row-security.sql"));
    private static readonly Lazy<string> UsageRowSecuritySql = new(() => ReadArtifact("assistant-workspace-usage-row-security.sql"));
    private static readonly Lazy<string> AuditRowSecuritySql = new(() => ReadArtifact("workspace-audit-row-security.sql"));

    /// <summary>The exact workspace invitation row security artifact, copied next to the test assembly.</summary>
    private static readonly Lazy<string> InvitationRowSecuritySql =
        new(() => ReadArtifact("workspace-invitation-row-security.sql"));

    /// <summary>The exact workspace assistant history row security artifact, copied next to the test assembly.</summary>
    private static readonly Lazy<string> HistoryRowSecuritySql =
        new(() => ReadArtifact("workspace-assistant-history-row-security.sql"));

    /// <summary>The pending invitation table, quoted.</summary>
    internal const string InvitationTable = """auth."WorkspaceInvitations" """;

    /// <summary>Every managed invitation policy, in ordinal order.</summary>
    internal const string InvitationPolicies = "account_read,owner_issue,tenant_lock,tenant_read,tenant_remove";

    /// <summary>The append-only workspace receipt table, quoted.</summary>
    internal const string AuditTable = """audit."WorkspaceAuditEvents" """;

    /// <summary>The directory tables under forced row security, all in the <c>auth</c> schema.</summary>
    internal static readonly string[] Tables =
        ["Workspaces", "WorkspaceMemberships", "WorkspaceRoles", "WorkspaceRoleAssignments", "WorkspaceRolePermissions", "WorkspaceOwnerOffers"];

    private static readonly Lazy<(string Sql, string[] Schemas)> ApplicationSchema = new(() =>
    {
        // Never connects: the script and schema list come from the application's EF model.
        using var db = new MyProjectDbContext(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql("Host=127.0.0.1").Options);
        var schemas = db.Model.GetEntityTypes().Select(e => e.GetSchema()).OfType<string>().Distinct().ToArray();
        var script = db.Database.GetMigrations().Any()
            ? db.GetService<IMigrator>().GenerateScript(options: MigrationsSqlGenerationOptions.NoTransactions)
            : db.Database.GenerateCreateScript();
        return (script, schemas);
    });

    /// <summary>Create a restricted-role database holding the application schema without row security.</summary>
    internal static Task<PostgresRestrictedRoleDatabase> CreateUnsecuredDatabaseAsync() =>
        PostgresRestrictedRoleDatabase.CreateAsync(ApplicationSchema.Value.Sql, ApplicationSchema.Value.Schemas);

    /// <summary>
    /// Create a restricted-role database holding the application schema and every applied row security artifact, with
    /// the receipts narrowed to the SELECT and INSERT grants owner preparation gives.
    /// </summary>
    internal static async Task<PostgresRestrictedRoleDatabase> CreateDatabaseAsync()
    {
        var database = await CreateUnsecuredDatabaseAsync();
        try
        {
            await ApplyRowSecurityAsync(database, database.OwnerRole);
            await ApplyAuditRowSecurityAsync(database, database.OwnerRole);
            await ApplyInvitationRowSecurityAsync(database, database.OwnerRole);
            await ApplyUsageRowSecurityAsync(database, database.OwnerRole);
            await ApplyPolicyRowSecurityAsync(database, database.OwnerRole);
            await ApplyFundingRowSecurityAsync(database, database.OwnerRole);
            await ApplyHistoryRowSecurityAsync(database, database.OwnerRole);
            await using (var connection = new NpgsqlConnection(database.AdminConnectionString))
            {
                await connection.OpenAsync();
                await using var revoke = new NpgsqlCommand(
                    $"""
                    REVOKE DELETE ON auth."AssistantWorkspaceUsage", auth."AssistantWorkspacePolicies", auth."AssistantWorkspaceKeys", auth."AssistantFundingUsage" FROM {database.RuntimeRole};
                    REVOKE UPDATE, DELETE ON auth."WorkspaceSupportGrants" FROM {database.RuntimeRole};
                    GRANT SELECT, INSERT, UPDATE ("EndedAt", "EndReason", "EndedByUserId") ON auth."WorkspaceSupportGrants" TO {database.RuntimeRole};
                    REVOKE UPDATE, DELETE ON {AuditTable}, auth."WorkspaceExchanges" FROM {database.RuntimeRole};
                    REVOKE INSERT, UPDATE, DELETE ON auth."WorkspaceInstallation" FROM {database.RuntimeRole};
                    """, connection);
                await revoke.ExecuteNonQueryAsync();
            }
            await VerifyRuntimeAsync(database);
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Run the artifact as its own command on a dedicated connection, as <paramref name="role"/> (or the superuser
    /// login when null) with the session's <paramref name="searchPath"/> (the fixture's <c>app</c> schema by
    /// default), the way an operator session would. The artifact opens and commits its own transaction; a failure
    /// leaves it aborted, and closing the connection rolls it back.
    /// </summary>
    internal static Task ApplyRowSecurityAsync(PostgresRestrictedRoleDatabase database, string? role,
        string searchPath = PostgresRestrictedRoleDatabase.Schema) =>
        ApplyArtifactAsync(database, RowSecuritySql.Value, role, searchPath);

    /// <summary>Run the workspace audit artifact the same way as <see cref="ApplyRowSecurityAsync"/>.</summary>
    internal static Task ApplyAuditRowSecurityAsync(PostgresRestrictedRoleDatabase database, string? role) =>
        ApplyArtifactAsync(database, AuditRowSecuritySql.Value, role, PostgresRestrictedRoleDatabase.Schema);

    /// <summary>Run the workspace invitation artifact the same way as <see cref="ApplyRowSecurityAsync"/>.</summary>
    internal static Task ApplyInvitationRowSecurityAsync(PostgresRestrictedRoleDatabase database, string? role) =>
        ApplyArtifactAsync(database, InvitationRowSecuritySql.Value, role, PostgresRestrictedRoleDatabase.Schema);

    /// <summary>Run the same usage policies as the production owner command.</summary>
    internal static Task ApplyUsageRowSecurityAsync(PostgresRestrictedRoleDatabase database, string role) =>
        ApplyArtifactAsync(database, UsageRowSecuritySql.Value, role, PostgresRestrictedRoleDatabase.Schema);

    /// <summary>Install the owner-managed workspace assistant policy.</summary>
    internal static Task ApplyPolicyRowSecurityAsync(PostgresRestrictedRoleDatabase database, string role) =>
        ApplyArtifactAsync(database, PolicyRowSecuritySql.Value, role, PostgresRestrictedRoleDatabase.Schema);

    /// <summary>Install the owner-managed assistant funding policies.</summary>
    internal static Task ApplyFundingRowSecurityAsync(PostgresRestrictedRoleDatabase database, string role) =>
        ApplyArtifactAsync(database, FundingRowSecuritySql.Value, role, PostgresRestrictedRoleDatabase.Schema);

    /// <summary>Run the workspace assistant history artifact the same way as <see cref="ApplyRowSecurityAsync"/>.</summary>
    internal static Task ApplyHistoryRowSecurityAsync(PostgresRestrictedRoleDatabase database, string? role) =>
        ApplyArtifactAsync(database, HistoryRowSecuritySql.Value, role, PostgresRestrictedRoleDatabase.Schema);

    /// <summary>
    /// Run <c>verify-workspace-assistant-history.sql</c> as one command on a fresh runtime-login connection, the way a
    /// deployment runs it with psql, after <paramref name="settings"/> if given.
    /// </summary>
    internal static async Task VerifyHistoryRuntimeAsync(PostgresRestrictedRoleDatabase database, string? settings = null)
    {
        await using var connection = await database.CreateRuntimeDataSource().OpenConnectionAsync();
        if (settings is not null)
        {
            await using var setup = new NpgsqlCommand(settings, connection);
            await setup.ExecuteNonQueryAsync();
        }

        await RuntimeDatabaseVerifier.VerifyWorkspaceHistoryAsync(connection, CancellationToken.None);
    }

    /// <summary>Install a fresh pending workspace for tests of the complete runtime preflight.</summary>
    internal static Task InstallPendingAsync(PostgresRestrictedRoleDatabase database) =>
        ApplyArtifactAsync(database, """
            WITH pending AS (
                INSERT INTO auth."Workspaces" ("Id", "Name", "Status") VALUES (gen_random_uuid(), 'Example', 'Pending')
                RETURNING "Id"
            )
            INSERT INTO auth."WorkspaceInstallation" ("Singleton", "DefaultWorkspaceId", "Multiple")
            SELECT true, "Id", false FROM pending
            """, null, PostgresRestrictedRoleDatabase.Schema);

    private static async Task ApplyArtifactAsync(PostgresRestrictedRoleDatabase database, string artifact, string? role,
        string searchPath)
    {
        await using var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(database.AdminConnectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        var session = role is null ? "" : $"SET ROLE {role}; ";
        await using (var setup = new NpgsqlCommand($"{session}SET search_path = {searchPath}", connection))
        {
            await setup.ExecuteNonQueryAsync();
        }
        await using var command = new NpgsqlCommand(artifact, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Run the same read-only verification as a deployment, logging in as the runtime role.</summary>
    internal static async Task VerifyRuntimeAsync(PostgresRestrictedRoleDatabase database, string? settings = null)
    {
        await using var connection = await database.CreateRuntimeDataSource().OpenConnectionAsync();
        if (settings is not null)
        {
            await using var setup = new NpgsqlCommand(settings, connection);
            await setup.ExecuteNonQueryAsync();
        }

        await RuntimeDatabaseVerifier.VerifyDirectoryAsync(connection, CancellationToken.None);
        await RuntimeDatabaseVerifier.VerifyWorkspaceAuditAsync(connection, CancellationToken.None);
        await RuntimeDatabaseVerifier.VerifyWorkspaceInvitationsAsync(connection, CancellationToken.None);
        await RuntimeDatabaseVerifier.VerifyWorkspaceUsageAsync(connection, CancellationToken.None);
        await RuntimeDatabaseVerifier.VerifyWorkspacePolicyAsync(connection, CancellationToken.None);
        await RuntimeDatabaseVerifier.VerifyAssistantFundingAsync(connection, CancellationToken.None);
        await RuntimeDatabaseVerifier.VerifyWorkspaceHistoryAsync(connection, CancellationToken.None);
        await RuntimeDatabaseVerifier.VerifyInstallationTableAsync(connection, CancellationToken.None);
    }

    /// <summary>Assert that every directory table exists, is owned by the owner role and forces row security.</summary>
    internal static async Task AssertForcedAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT c.relname::text, pg_get_userbyid(c.relowner)::text, c.relrowsecurity, c.relforcerowsecurity
            FROM pg_class c WHERE c.relnamespace = 'auth'::regnamespace AND c.relname = ANY (@tables)
            ORDER BY c.relname COLLATE "C"
            """, connection);
        command.Parameters.AddWithValue("tables", Tables);
        await using var reader = await command.ExecuteReaderAsync();

        var tables = new List<string>();
        while (await reader.ReadAsync())
        {
            tables.Add(reader.GetString(0));
            Assert.Equal(database.OwnerRole, reader.GetString(1));
            Assert.True(reader.GetBoolean(2));
            Assert.True(reader.GetBoolean(3));
        }
        Assert.Equal(Tables.Order(StringComparer.Ordinal), tables);
    }

    /// <summary>Assert that the workspace receipt table is owned by the owner role and forces both managed policies.</summary>
    internal static async Task AssertAuditForcedAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT pg_get_userbyid(c.relowner)::text, c.relrowsecurity AND c.relforcerowsecurity,
                (SELECT string_agg(p.polname, ',' ORDER BY p.polname) FROM pg_policy p WHERE p.polrelid = c.oid)
            FROM pg_class c WHERE c.oid = '{AuditTable.Trim()}'::regclass
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal((database.OwnerRole, true, "tenant_append,tenant_read"),
            (reader.GetString(0), reader.GetBoolean(1), reader.GetString(2)));
    }

    /// <summary>Assert that the invitation table is owned by the owner role and forces exactly the managed policies.</summary>
    internal static async Task AssertInvitationsForcedAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT pg_get_userbyid(c.relowner)::text, c.relrowsecurity AND c.relforcerowsecurity,
                (SELECT string_agg(p.polname, ',' ORDER BY p.polname) FROM pg_policy p WHERE p.polrelid = c.oid)
            FROM pg_class c WHERE c.oid = '{InvitationTable.Trim()}'::regclass
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal((database.OwnerRole, true, InvitationPolicies),
            (reader.GetString(0), reader.GetBoolean(1), reader.GetString(2)));
    }

    private static string ReadArtifact(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Postgres", name));
}
