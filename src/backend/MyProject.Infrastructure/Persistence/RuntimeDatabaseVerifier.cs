using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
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
    private static readonly Lazy<string> WorkspaceHistoryChecks = new(() => TransactionBody(WorkspaceHistoryScript.Value));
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
            await TableOwnership.VerifyAsync(connection, TableOwnership.Review(db), cancellationToken);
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
        // The retention purge reuses the checks inside its own transaction: refuse a script it could not reuse here.
        _ = WorkspaceHistoryChecks.Value;
        await using var command = new NpgsqlCommand(WorkspaceHistoryScript.Value, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Run the same history checks inside the caller's open transaction, under the locks it already holds, so the
    /// verified policies are the ones its next statement runs under. The checks run read-only in a savepoint that is
    /// always rolled back: their <c>SET LOCAL</c> settings and the read-only mode end there, the caller's earlier
    /// locks and settings stay, and the caller's transaction remains usable after a refusal.
    /// </summary>
    /// <param name="db">Context whose current transaction runs the checks. Nothing in it may be bound yet.</param>
    /// <param name="cancellationToken">Cancels the checks. The savepoint is rolled back regardless.</param>
    internal static async Task VerifyWorkspaceHistoryInTransactionAsync(MyProjectDbContext db,
        CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction?.GetDbTransaction() is not NpgsqlTransaction transaction)
        {
            throw new InvalidOperationException("The workspace assistant history checks require an open transaction.");
        }

        const string savepoint = "workspace_history_checks";
        var checks = "SET TRANSACTION READ ONLY;\n" + WorkspaceHistoryChecks.Value;
        await transaction.SaveAsync(savepoint, cancellationToken);
        try
        {
            await using var command = new NpgsqlCommand(checks, transaction.Connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            await transaction.RollbackAsync(savepoint, CancellationToken.None);
            await transaction.ReleaseAsync(savepoint, CancellationToken.None);
        }
    }

    /// <summary>
    /// The statements between a verification script's own <c>BEGIN READ ONLY;</c> and <c>COMMIT;</c>, for a caller
    /// that supplies the transaction. Fails closed unless the rest is exactly comments, single-statement <c>SET LOCAL</c>
    /// lines and one <c>DO $verify$</c> block, which PostgreSQL never lets end the caller's transaction.
    /// </summary>
    /// <param name="script">Verification script text, as embedded.</param>
    internal static string TransactionBody(string script)
    {
        var lines = script.ReplaceLineEndings("\n").Split('\n');
        var begin = Array.FindIndex(lines, line => !IsBlankOrComment(line));
        var end = Array.FindLastIndex(lines, line => !IsBlankOrComment(line));
        var open = Array.IndexOf(lines, "DO $verify$");
        var close = Array.IndexOf(lines, "$verify$;");
        if (begin < 0 || lines[begin] != "BEGIN READ ONLY;" || lines[end] != "COMMIT;"
            || open <= begin || close <= open || close >= end
            || Array.LastIndexOf(lines, "DO $verify$") != open || Array.LastIndexOf(lines, "$verify$;") != close
            || !lines[(begin + 1)..open].All(line => IsBlankOrComment(line) || IsSingleSetLocal(line))
            || !lines[(close + 1)..end].All(IsBlankOrComment))
        {
            throw new InvalidOperationException(
                "A database verification script no longer has the expected transaction boundaries.");
        }

        return string.Join('\n', lines[(begin + 1)..end]);

        static bool IsBlankOrComment(string line) =>
            string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("--", StringComparison.Ordinal);

        // One statement per line, so no other statement can hide behind a SET LOCAL.
        static bool IsSingleSetLocal(string line) =>
            line.StartsWith("SET LOCAL ", StringComparison.Ordinal) && line.IndexOf(';') == line.Length - 1;
    }

    /// <summary>Require a fresh installation or reviewed cutover before serving requests or running jobs.</summary>
    /// <param name="connection">Open runtime connection outside any transaction.</param>
    /// <param name="cancellationToken">Startup cancellation.</param>
    internal static async Task VerifyInstallationAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await VerifyInstallationTableAsync(connection, cancellationToken);
        await using var verify = new NpgsqlCommand("""SELECT count(*) = 1 AND bool_and("Singleton") FROM auth."WorkspaceInstallation" """, connection);
        if (await verify.ExecuteScalarAsync(cancellationToken) is not true)
        {
            throw new InvalidOperationException("Workspace installation missing. Complete database preparation or the reviewed offline cutover before startup.");
        }
    }

    /// <summary>
    /// Verify the read-only installation contract even before an offline cutover has been applied. Only the owner
    /// and the runtime's own plain SELECT may appear in its ACLs, so no third role can change the installation mode.
    /// </summary>
    internal static async Task VerifyInstallationTableAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        const string query = """
            SELECT c.relkind = 'r' AND NOT c.relrowsecurity AND NOT c.relhassubclass
                AND c.relowner <> current_user::regrole AND has_table_privilege(c.oid, 'SELECT')
                AND (SELECT count(DISTINCT k.contype) = 3
                     FROM pg_catalog.pg_constraint k
                     WHERE k.conrelid = c.oid AND k.convalidated AND NOT k.condeferrable
                       AND (
                           (k.contype = 'p' AND pg_catalog.pg_get_constraintdef(k.oid) = 'PRIMARY KEY ("Singleton")')
                           OR (k.contype = 'c' AND pg_catalog.pg_get_expr(k.conbin, k.conrelid) = '"Singleton"')
                           OR (k.contype = 'f' AND k.confrelid = 'auth."Workspaces"'::regclass
                               AND k.confdeltype = 'r' AND k.confupdtype = 'a'
                               AND k.conkey = ARRAY[(SELECT attnum FROM pg_catalog.pg_attribute
                                   WHERE attrelid = c.oid AND attname = 'DefaultWorkspaceId')]
                               AND k.confkey = ARRAY[(SELECT attnum FROM pg_catalog.pg_attribute
                                   WHERE attrelid = k.confrelid AND attname = 'Id')])
                       ))
                AND (SELECT count(*) = 3 FROM pg_catalog.pg_attribute attr
                     WHERE attr.attrelid = c.oid AND attr.attnotnull AND NOT attr.attisdropped
                       AND attr.attname IN ('Singleton', 'Multiple', 'DefaultWorkspaceId'))
                AND NOT EXISTS (
                    SELECT FROM pg_catalog.aclexplode(c.relacl) a
                    WHERE a.grantee = 0 OR (a.grantee = current_user::regrole AND
                        (a.privilege_type <> 'SELECT' OR a.is_grantable))
                       OR a.grantee NOT IN (c.relowner, current_user::regrole))
                AND NOT EXISTS (
                    SELECT FROM pg_catalog.pg_attribute attr, pg_catalog.aclexplode(attr.attacl) a
                    WHERE attr.attrelid = c.oid AND a.grantee <> c.relowner)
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
