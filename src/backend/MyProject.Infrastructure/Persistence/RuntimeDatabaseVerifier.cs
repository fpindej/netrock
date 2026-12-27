using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MyProject.Infrastructure.Persistence;

/// <summary>Read-only checks on a direct runtime connection before application traffic or job dispatch.</summary>
internal static class RuntimeDatabaseVerifier
{
    /// <summary>Last schema installed by the pinned Hangfire.PostgreSql package.</summary>
    internal const int HangfireVersion = 23;

    /// <summary>Writable tables in the pinned job store. The schema version itself is read-only.</summary>
    internal static readonly string[] JobTables =
    [
        "aggregatedcounter", "counter", "hash", "job", "jobparameter", "jobqueue", "list", "lock", "server", "set", "state"
    ];

    // Use the same versioned SQL as the operator's psql preflight, including its read-only transaction.
    private static readonly Lazy<string> DirectoryScript = new(() => ReadScript("verify-workspace-directory.sql"));
    private static readonly Lazy<string> WorkspaceAuditScript = new(() => ReadScript("verify-workspace-audit.sql"));
    private static readonly Lazy<string> WorkspacePolicyScript = new(() => ReadScript("verify-assistant-workspace-policy.sql"));
    private static readonly Lazy<string> WorkspaceHistoryScript = new(() => ReadScript("verify-workspace-assistant-history.sql"));
    private static readonly Lazy<string> WorkspaceUsageScript = new(() => ReadScript("verify-assistant-workspace-usage.sql"));
    private static readonly Lazy<string> WorkspaceInvitationScript = new(() => ReadScript("verify-workspace-invitations.sql"));

    /// <summary>Verify the configured runtime connection before seeding, never as the migration owner.</summary>
    /// <param name="db">Application context supplied by the host.</param>
    /// <param name="jobsEnabled">Whether this process uses Hangfire.</param>
    /// <param name="cancellationToken">Startup cancellation.</param>
    internal static async Task VerifyAsync(MyProjectDbContext db, bool jobsEnabled, CancellationToken cancellationToken)
    {
        if (!db.Database.IsNpgsql())
        {
            // The component host also runs against EF InMemory.
            return;
        }

        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
            await VerifyDirectoryAsync(connection, cancellationToken);
            await VerifyWorkspaceAuditAsync(connection, cancellationToken);
            await VerifyWorkspaceInvitationsAsync(connection, cancellationToken);
            await VerifyWorkspaceUsageAsync(connection, cancellationToken);
            await VerifyWorkspacePolicyAsync(connection, cancellationToken);
            await VerifyWorkspaceHistoryAsync(connection, cancellationToken);
            await VerifyInstallationAsync(connection, cancellationToken);
            if (jobsEnabled)
            {
                await VerifyHangfireAsync(connection, cancellationToken);
            }

            // Uninitialized templates have no migration assembly entries. Once initialized,
            // require the exact migration history, including the absence of unknown newer migrations.
            var expected = db.Database.GetMigrations().ToArray();
            if (expected.Length > 0 && !expected.SequenceEqual(
                    await db.Database.GetAppliedMigrationsAsync(cancellationToken), StringComparer.Ordinal))
            {
                throw new InvalidOperationException("The database migration history does not match this application version.");
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>Checks login privileges, directory policies and the absence of inherited workspace context.</summary>
    /// <param name="connection">Open runtime connection outside any transaction. Dispose it on failure.</param>
    /// <param name="cancellationToken">Startup cancellation.</param>
    internal static async Task VerifyDirectoryAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(DirectoryScript.Value, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Checks the append-only grants and forced policies on workspace receipts, after the directory check.</summary>
    /// <param name="connection">Open runtime connection outside any transaction. Dispose it on failure.</param>
    /// <param name="cancellationToken">Startup cancellation.</param>
    internal static async Task VerifyWorkspaceAuditAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(WorkspaceAuditScript.Value, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Checks the forced policies that keep pending invitations out of ordinary workspace and account reads.</summary>
    /// <param name="connection">Open runtime connection outside any transaction. Dispose it on failure.</param>
    /// <param name="cancellationToken">Startup cancellation.</param>
    internal static async Task VerifyWorkspaceInvitationsAsync(NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(WorkspaceInvitationScript.Value, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Checks that usage counters are workspace-scoped and the runtime cannot delete them.</summary>
    internal static async Task VerifyWorkspaceUsageAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(WorkspaceUsageScript.Value, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Checks that a restrictive or missing policy cannot silently expose deployment defaults.</summary>
    internal static async Task VerifyWorkspacePolicyAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(WorkspacePolicyScript.Value, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Checks membership-private conversations and append-only encrypted exchanges.</summary>
    internal static async Task VerifyWorkspaceHistoryAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(WorkspaceHistoryScript.Value, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Legacy routes cannot serve a database that has already cut over to workspace access.</summary>
    /// <param name="connection">Open runtime connection outside any transaction.</param>
    /// <param name="cancellationToken">Startup cancellation.</param>
    internal static async Task VerifyInstallationAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await VerifyInstallationTableAsync(connection, cancellationToken);
        await using var verify = new NpgsqlCommand("""SELECT NOT EXISTS (SELECT FROM auth."WorkspaceInstallation")""", connection);
        if (await verify.ExecuteScalarAsync(cancellationToken) is not true)
        {
            throw new InvalidOperationException("This build requires an empty, read-only workspace installation table.");
        }
    }

    /// <summary>Verify the read-only installation contract even before an offline cutover has been applied.</summary>
    internal static async Task VerifyInstallationTableAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        const string query = """
            SELECT c.relkind = 'r' AND NOT c.relrowsecurity AND NOT c.relhassubclass
                AND c.relowner <> current_user::regrole AND has_table_privilege(c.oid, 'SELECT')
                AND NOT EXISTS (
                    SELECT FROM pg_catalog.aclexplode(c.relacl) a
                    WHERE a.grantee = 0 OR (a.grantee = current_user::regrole AND
                        (a.privilege_type <> 'SELECT' OR a.is_grantable)))
                AND NOT EXISTS (
                    SELECT FROM pg_catalog.pg_attribute attr, pg_catalog.aclexplode(attr.attacl) a
                    WHERE attr.attrelid = c.oid AND a.grantee IN (0, current_user::regrole))
            FROM pg_catalog.pg_class c WHERE c.oid = 'auth."WorkspaceInstallation"'::regclass
            """;
        await using var verify = new NpgsqlCommand(query, connection);
        const string message = "This build requires a read-only workspace installation table. Check migrations and grants.";
        try
        {
            if (await verify.ExecuteScalarAsync(cancellationToken) is not true)
            {
                throw new InvalidOperationException(message);
            }
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InsufficientPrivilege)
        {
            throw new InvalidOperationException(message, ex);
        }
    }

    /// <summary>Refuses missing, older and newer job stores before Hangfire starts any workers.</summary>
    /// <param name="connection">Open runtime connection.</param>
    /// <param name="cancellationToken">Startup cancellation.</param>
    internal static async Task VerifyHangfireVersionAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT max(version) FROM hangfire.schema", connection);
        if (await command.ExecuteScalarAsync(cancellationToken) is not int version || version != HangfireVersion)
        {
            throw new InvalidOperationException(
                $"Expected Hangfire schema version {HangfireVersion}. Run database preparation for this application version.");
        }
    }

    /// <summary>Check both the package version and access as the runtime login.</summary>
    internal static async Task VerifyHangfireAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await VerifyHangfireVersionAsync(connection, cancellationToken);
        // The installer can be up to date even if the latest grant step failed. Check the
        // package tables explicitly so a missing table cannot disappear from the inventory.
        const string grants = """
            WITH required(name) AS (SELECT unnest(@jobs::text[]))
            SELECT NOT EXISTS (
                SELECT FROM required r
                LEFT JOIN pg_catalog.pg_class c ON c.relnamespace = 'hangfire'::regnamespace AND c.relname = r.name
                WHERE c.oid IS NULL OR c.relkind <> 'r' OR c.relowner = current_user::regrole OR
                      NOT (has_table_privilege(c.oid, 'SELECT') AND has_table_privilege(c.oid, 'INSERT') AND
                           has_table_privilege(c.oid, 'UPDATE') AND has_table_privilege(c.oid, 'DELETE'))
            ) AND NOT EXISTS (
                SELECT FROM pg_catalog.pg_class c WHERE c.relnamespace = 'hangfire'::regnamespace AND c.relkind = 'S'
                  AND (c.relowner = current_user::regrole OR NOT has_sequence_privilege(c.oid, 'USAGE'))
            )
            """;
        await using var verify = new NpgsqlCommand(grants, connection);
        verify.Parameters.AddWithValue("jobs", JobTables);
        if (await verify.ExecuteScalarAsync(cancellationToken) is not true)
        {
            throw new InvalidOperationException("The Hangfire storage tables or runtime grants are incomplete.");
        }
    }

    private static string ReadScript(string resource)
    {
        using var stream = typeof(RuntimeDatabaseVerifier).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Missing runtime database check: {resource}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
