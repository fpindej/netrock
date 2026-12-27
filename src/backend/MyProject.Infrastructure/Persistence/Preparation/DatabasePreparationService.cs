using System.Text;
using System.Text.RegularExpressions;
using Hangfire.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MyProject.Infrastructure.Persistence.Preparation;

/// <summary>
/// Prepares one application database for a split role model, run once by an explicit owner process before the API
/// starts. Over a single owner connection, holding a session advisory lock so two runs never interleave, it:
/// <list type="number">
/// <item>refuses unless the owner and runtime roles are separated (<see cref="DatabasePreparationQueries.Problems"/>,
/// forbidden state only), before changing anything;</item>
/// <item>applies the production EF migrations;</item>
/// <item>when Hangfire is enabled, runs the pinned Hangfire.PostgreSql installer in its schema;</item>
/// <item>installs the embedded <c>workspace-directory-row-security.sql</c>, <c>workspace-audit-row-security.sql</c> and
/// <c>workspace-invitation-row-security.sql</c> plus the assistant workspace usage artifacts, each of which commits on its own;</item>
/// <item>grants the runtime role data access on exactly the allowed objects and re-validates in the same transaction,
/// committing the grants only when nothing is missing or forbidden.</item>
/// </list>
/// Production uses an existing runtime role. Only local AppHost preparation bootstraps the development login.
/// </summary>
/// <param name="logger">The logger for step progress and refusals.</param>
/// <param name="applySchema">
/// Brings the schema to the current model. Production code uses <see cref="ApplyMigrationsAsync"/>; only template tests,
/// which have no migrations before init, substitute it.
/// </param>
internal sealed partial class DatabasePreparationService(
    ILogger<DatabasePreparationService> logger,
    Func<MyProjectDbContext, CancellationToken, Task> applySchema)
{
    /// <summary>The manifest name of the embedded row security artifact.</summary>
    internal const string RowSecurityResource = "DatabasePreparation.workspace-directory-row-security.sql";

    /// <summary>The manifest name of the embedded workspace audit row security artifact.</summary>
    internal const string AuditRowSecurityResource = "DatabasePreparation.workspace-audit-row-security.sql";

    /// <summary>The manifest name of the embedded workspace invitation row security artifact.</summary>
    internal const string InvitationRowSecurityResource = "DatabasePreparation.workspace-invitation-row-security.sql";

    /// <summary>Owner-only installation of the assistant quota policies.</summary>
    internal const string UsageRowSecurityResource = "DatabasePreparation.assistant-workspace-usage-row-security.sql";

    /// <summary>Session advisory lock key held for a whole run.</summary>
    internal const long AdvisoryLockKey = 0x4442_5052_4550_0001;

    /// <summary>Creates the production service, which applies the EF migrations.</summary>
    /// <param name="logger">The logger for step progress and refusals.</param>
    public DatabasePreparationService(ILogger<DatabasePreparationService> logger)
        : this(logger, ApplyMigrationsAsync)
    {
    }

    /// <summary>
    /// Prepare the database the owner connection points at. Throws <see cref="DatabasePreparationException"/> when the
    /// roles or objects violate the separation; database errors propagate. A failure leaves the steps before it applied
    /// and the steps after it untouched; the grants are never partially committed.
    /// </summary>
    /// <param name="request">The owner connection, runtime role and Hangfire switch.</param>
    /// <param name="cancellationToken">Cancels between and within steps.</param>
    /// <param name="developmentPassword">Only provided by the local development AppHost.</param>
    public async Task PrepareAsync(DatabasePreparationRequest request, CancellationToken cancellationToken,
        string? developmentPassword = null)
    {
        if (!RoleName().IsMatch(request.RuntimeRole))
        {
            throw new DatabasePreparationException(["The runtime role name must be a lowercase PostgreSQL identifier."]);
        }

        var builder = new NpgsqlConnectionStringBuilder(request.OwnerConnectionString)
        {
            Pooling = false,
            ApplicationName = "database-preparation"
        };
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        // Retry only connection establishment. Once we take the session lock, no step may be replayed blindly.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await connection.OpenAsync(cancellationToken);
                break;
            }
            catch (NpgsqlException error) when (error.IsTransient && attempt < 4)
            {
                await Task.Delay(TimeSpan.FromSeconds(1 << attempt), cancellationToken);
            }
        }

        if (await ScalarAsync(connection, "SELECT pg_try_advisory_lock(@key)", cancellationToken,
                new NpgsqlParameter("key", AdvisoryLockKey)) is not true)
        {
            throw new DatabasePreparationException(["Another database preparation is running."]);
        }

        if (developmentPassword is not null)
        {
            await DevelopmentRuntimeLogin.ProvisionAsync(connection, request.RuntimeRole, developmentPassword, cancellationToken);
        }

        // The model, not the catalog, decides which tables the runtime role may use.
        await using var context = new MyProjectDbContext(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(connection).Options);
        var tables = context.Model.GetRelationalModel().Tables
            .Select(table => (Schema: table.Schema ?? "public", table.Name))
            .Distinct().OrderBy(table => table.Schema, StringComparer.Ordinal)
            .ThenBy(table => table.Name, StringComparer.Ordinal).ToArray();
        var scope = new Scope(request.RuntimeRole, tables.Select(t => t.Schema).ToArray(),
            tables.Select(t => t.Name).ToArray(), request.HangfireEnabled, developmentPassword is not null);

        await RefuseOnProblemsAsync(connection, scope, complete: false, transaction: null, cancellationToken);
        logger.LogInformation("Database preparation: role separation checked for {TableCount} mapped tables",
            tables.Length);

        // An unscoped owner migration must fail if row policies would silently filter data.
        // This PostgreSQL setting cannot grant a role permission to bypass those policies.
        await ExecuteAsync(connection, "SET row_security = off", cancellationToken);
        await applySchema(context, cancellationToken);
        await ExecuteAsync(connection, "RESET row_security", cancellationToken);
        logger.LogInformation("Database preparation: schema is current");

        if (request.HangfireEnabled)
        {
            PostgreSqlObjectsInstaller.Install(connection, DatabasePreparationQueries.HangfireSchema);
            await RuntimeDatabaseVerifier.VerifyHangfireVersionAsync(connection, cancellationToken);
            logger.LogInformation("Database preparation: Hangfire schema is current");
        }

        await ExecuteAsync(connection, await ReadResourceAsync(RowSecurityResource, cancellationToken), cancellationToken);
        logger.LogInformation("Database preparation: workspace directory row security installed");

        await ExecuteAsync(connection, await ReadResourceAsync(AuditRowSecurityResource, cancellationToken),
            cancellationToken);
        logger.LogInformation("Database preparation: workspace audit row security installed");

        await ExecuteAsync(connection, await ReadResourceAsync(InvitationRowSecurityResource, cancellationToken),
            cancellationToken);
        logger.LogInformation("Database preparation: workspace invitation row security installed");

        await ExecuteAsync(connection, await ReadResourceAsync(UsageRowSecurityResource, cancellationToken),
            cancellationToken);
        logger.LogInformation("Database preparation: assistant workspace usage row security installed");

        await GrantAsync(connection, scope, cancellationToken);
        logger.LogInformation("Database preparation: runtime grants applied and verified");
    }

    /// <summary>
    /// The production schema step: apply every pending EF migration. Refuses without migrations, because creating the
    /// schema from the model would leave no history for later migrations.
    /// </summary>
    /// <param name="context">A context over the owner connection.</param>
    /// <param name="cancellationToken">Cancels the migration.</param>
    internal static async Task ApplyMigrationsAsync(MyProjectDbContext context, CancellationToken cancellationToken)
    {
        var migrations = context.Database.GetMigrations().ToArray();
        if (migrations.Length == 0)
        {
            throw new DatabasePreparationException(["The application has no EF migrations. Initialize the project first."]);
        }
        var applied = (await context.Database.GetAppliedMigrationsAsync(cancellationToken)).ToArray();
        if (!migrations.Take(applied.Length).SequenceEqual(applied, StringComparer.Ordinal))
        {
            throw new DatabasePreparationException(["The installed migrations are not a prefix of this application's history."]);
        }

        await context.Database.MigrateAsync(cancellationToken);
    }

    private async Task GrantAsync(NpgsqlConnection connection, Scope scope, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteAsync(connection, "SET LOCAL search_path = pg_catalog, pg_temp; SET LOCAL lock_timeout = '10s'",
            cancellationToken, transaction);

        var runtime = (string)(await ScalarAsync(connection, "SELECT quote_ident(@runtime)", cancellationToken,
            new NpgsqlParameter("runtime", scope.RuntimeRole)))!;
        var targets = new Dictionary<string, List<string>> { ["n"] = [], ["t"] = [], ["s"] = [], ["r"] = [], ["a"] = [], ["c"] = [] };
        await using (var command = scope.Command(connection, DatabasePreparationQueries.GrantTargets, transaction))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                targets[reader.GetString(0)].Add(reader.GetString(1));
            }
        }

        // Identifiers cannot be parameterized: each one is quoted by the server from a catalog or validated name.
        var grants = new StringBuilder();
        AppendGrant(grants, "USAGE ON SCHEMA", targets["n"], runtime);
        AppendGrant(grants, "SELECT, INSERT, UPDATE, DELETE ON TABLE", targets["t"], runtime);
        AppendGrant(grants, "SELECT, INSERT, UPDATE ON TABLE", targets["c"], runtime);
        AppendGrant(grants, "SELECT, INSERT ON TABLE", targets["a"], runtime);
        AppendGrant(grants, "SELECT ON TABLE", targets["r"], runtime);
        AppendGrant(grants, "USAGE, SELECT ON SEQUENCE", targets["s"], runtime);
        if (grants.Length > 0)
        {
            await ExecuteAsync(connection, grants.ToString(), cancellationToken, transaction);
        }

        await RefuseOnProblemsAsync(connection, scope, complete: true, transaction, cancellationToken);
        await transaction.CommitAsync(CancellationToken.None);
    }

    private static void AppendGrant(StringBuilder grants, string privileges, List<string> targets, string runtime)
    {
        if (targets.Count > 0)
        {
            grants.Append($"GRANT {privileges} {string.Join(", ", targets)} TO {runtime};\n");
        }
    }

    private async Task RefuseOnProblemsAsync(NpgsqlConnection connection, Scope scope, bool complete,
        NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        var owned = transaction ?? await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await ExecuteAsync(connection, "SET LOCAL search_path = pg_catalog, pg_temp", cancellationToken, owned);
            await using var command = scope.Command(connection, DatabasePreparationQueries.Problems, owned);
            command.Parameters.AddWithValue("complete", complete);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                problems.Add(reader.GetString(0));
            }
        }
        finally
        {
            if (transaction is null)
            {
                await owned.DisposeAsync();
            }
        }

        if (problems.Count > 0)
        {
            logger.LogError("Database preparation refused: {Problems}", problems);
            throw new DatabasePreparationException(problems);
        }
    }

    private static async Task<string> ReadResourceAsync(string resource, CancellationToken cancellationToken)
    {
        await using var stream = typeof(DatabasePreparationService).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Embedded resource {resource} is missing.");
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql,
        CancellationToken cancellationToken, NpgsqlParameter parameter)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add(parameter);
        return await command.ExecuteScalarAsync(cancellationToken);
    }

    /// <summary>A lowercase identifier that needs no quoting, at most PostgreSQL's 63 bytes.</summary>
    [GeneratedRegex(@"^[a-z_][a-z0-9_]{0,62}\z")]
    private static partial Regex RoleName();

    /// <summary>The parameters shared by the catalog queries.</summary>
    private sealed record Scope(string RuntimeRole, string[] Schemas, string[] Tables, bool Hangfire, bool Development)
    {
        public NpgsqlCommand Command(NpgsqlConnection connection, string sql, NpgsqlTransaction? transaction)
        {
            var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("runtime", RuntimeRole);
            command.Parameters.AddWithValue("schemas", Schemas);
            command.Parameters.AddWithValue("tables", Tables);
            command.Parameters.AddWithValue("hangfire", Hangfire);
            command.Parameters.AddWithValue("jobs", RuntimeDatabaseVerifier.JobTables);
            command.Parameters.AddWithValue("development", Development);
            return command;
        }
    }
}
