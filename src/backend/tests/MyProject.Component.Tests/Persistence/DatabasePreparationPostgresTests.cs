using System.Security.Cryptography;
using Hangfire;
using Hangfire.Common;
using Hangfire.PostgreSql;
using Hangfire.Storage;
using Microsoft.EntityFrameworkCore;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Persistence.Preparation;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// <see cref="DatabasePreparationService"/> on a disposable server. The fixture's NOLOGIN owner becomes a login that owns
/// the database, so it can create schemas and the migrations history in <c>public</c> like a production owner; the
/// fixture's runtime login is the preexisting data-only role. Template runs have no migrations, so the schema step
/// falls back to <c>EnsureCreated</c> the way <see cref="IdentityPostgresDatabase"/> does; initialized projects run the
/// production migration step.
/// </summary>
public sealed class DatabasePreparationPostgresTests
{
    private const string Dml = "DELETE,INSERT,SELECT,UPDATE";

    /// <summary>The tables the pinned Hangfire installer (schema version 23) creates.</summary>
    private static readonly string[] HangfireTables =
    [
        "aggregatedcounter", "counter", "hash", "job", "jobparameter", "jobqueue", "list", "lock", "schema", "server",
        "set", "state"
    ];

    [Fact]
    public async Task Prepare_InvalidRuntimeRoleName_RefusesBeforeConnecting()
    {
        var service = new DatabasePreparationService(new CapturingLogger<DatabasePreparationService>());

        var error = await Assert.ThrowsAsync<DatabasePreparationException>(() => service.PrepareAsync(
            new DatabasePreparationRequest("Host=192.0.2.1;Timeout=1", "runtime; DROP ROLE x", true),
            CancellationToken.None));

        Assert.Contains("lowercase PostgreSQL identifier", Assert.Single(error.Problems));
    }

    [Theory]
    [InlineData("public", "Orders")]
    [InlineData("public", "Users")]
    [InlineData("auth", "users")]
    [InlineData("auth", "WorkspaceNotes")]
    public void UnreviewedMapping_FailsClosedEvenWithAFamiliarName(string schema, string name)
    {
        var refused = Assert.Throws<InvalidOperationException>(() => TableOwnership.RequiresWorkspacePolicy(schema, name));
        Assert.Contains($"{schema}.{name}", refused.Message);
    }

    [PostgresFact]
    public async Task WorkspaceExtension_RequiresATableWithForcedPoliciesEvenOnAnExistingDatabase()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var owner = await MakeOwnerLoginAsync(database);
        await Service().PrepareAsync(Request(database, owner, hangfire: false), CancellationToken.None);
        await using var connection = await database.CreateRuntimeDataSource().OpenConnectionAsync();
        Task Verify() => TableOwnership.VerifyAsync(connection,
            [("auth", "Users", false), ("public", "orders", true)], CancellationToken.None);

        var missing = await Assert.ThrowsAsync<InvalidOperationException>(Verify);
        Assert.Contains("public.orders", missing.Message);
        await AdminExecuteAsync(database, """
            CREATE TABLE public.orders (workspace_id uuid NOT NULL);
            ALTER TABLE public.orders ENABLE ROW LEVEL SECURITY;
            ALTER TABLE public.orders FORCE ROW LEVEL SECURITY;
            """);
        await Assert.ThrowsAsync<InvalidOperationException>(Verify);
        await AdminExecuteAsync(database, "CREATE POLICY deny ON public.orders USING (false)");
        await Verify();
        await AdminExecuteAsync(database, "ALTER TABLE public.orders NO FORCE ROW LEVEL SECURITY");
        await Assert.ThrowsAsync<InvalidOperationException>(Verify);
    }

    [PostgresFact]
    public async Task Prepare_FreshAndRepeated_CreatesOnePendingWorkspaceWithoutMembershipOrOwner()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var owner = await MakeOwnerLoginAsync(database);
        var request = Request(database, owner, hangfire: false);
        const string query = """
            SELECT w."Id" FROM auth."WorkspaceInstallation" i
            JOIN auth."Workspaces" w ON w."Id" = i."DefaultWorkspaceId"
            WHERE i."Singleton" AND NOT i."Multiple" AND w."Status" = 'Pending'
            """;

        await Service().PrepareAsync(request, CancellationToken.None);
        var first = await AdminScalarAsync<Guid>(database, query);
        Assert.NotEqual(Guid.Empty, first);
        await Service().PrepareAsync(request, CancellationToken.None);
        Assert.Equal(first, await AdminScalarAsync<Guid>(database, query));
        var refused = await Assert.ThrowsAsync<DatabasePreparationException>(() =>
            Service().PrepareAsync(request with { InitializeMultipleWorkspaces = true }, CancellationToken.None));
        Assert.Contains("offline transition", Assert.Single(refused.Problems));
        Assert.Equal(first, await AdminScalarAsync<Guid>(database, query));
        Assert.Equal(1L, await AdminScalarAsync<long>(database, """SELECT count(*) FROM auth."Workspaces" """));
        Assert.Equal(0L, await AdminScalarAsync<long>(database, """SELECT count(*) FROM auth."WorkspaceMemberships" """));
        Assert.Equal(0L, await AdminScalarAsync<long>(database, """SELECT count(*) FROM auth."WorkspaceOwnerOffers" """));
    }

    [PostgresFact]
    public async Task Prepare_ExplicitFreshOptIn_PersistsModeWithoutCreatingAnyMembership()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var owner = await MakeOwnerLoginAsync(database);
        var request = Request(database, owner, hangfire: false);
        var optIn = request with { InitializeMultipleWorkspaces = true };
        await Service().PrepareAsync(optIn, CancellationToken.None);
        const string query = """
            SELECT w."Id" FROM auth."WorkspaceInstallation" i
            JOIN auth."Workspaces" w ON w."Id" = i."DefaultWorkspaceId"
            WHERE i."Singleton" AND i."Multiple" AND w."Status" = 'Pending'
            """;
        var first = await AdminScalarAsync<Guid>(database, query);
        Assert.NotEqual(Guid.Empty, first);
        await Service().PrepareAsync(optIn, CancellationToken.None);
        await Service().PrepareAsync(request, CancellationToken.None);
        Assert.Equal(first, await AdminScalarAsync<Guid>(database, query));
        Assert.Equal(1L, await AdminScalarAsync<long>(database, """
            SELECT count(*) FROM audit."AuditEvents" e CROSS JOIN auth."WorkspaceInstallation" i
            WHERE e."Action" = 'AdminEnableMultipleWorkspaces' AND e."UserId" IS NULL
              AND e."Metadata" ->> 'source' = 'database-preparation v1'
              AND e."Metadata" ->> 'databaseLogin' = (SELECT tableowner FROM pg_tables
                  WHERE schemaname = 'auth' AND tablename = 'WorkspaceInstallation')
              AND e."Metadata" ->> 'tenantId' = i."DefaultWorkspaceId"::text
            """));
        Assert.Equal(1L, await AdminScalarAsync<long>(database, """SELECT count(*) FROM auth."Workspaces" """));
        Assert.Equal(0L, await AdminScalarAsync<long>(database, """SELECT count(*) FROM auth."WorkspaceMemberships" """));
    }

    [PostgresFact]
    public async Task Prepare_PopulatedWithoutInstallation_NeverInfersTheDefaultWorkspace()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var owner = await MakeOwnerLoginAsync(database);
        var service = new DatabasePreparationService(new CapturingLogger<DatabasePreparationService>(), async (db, ct) =>
        {
            await ApplyTestSchemaAsync(db, ct);
            await db.Database.ExecuteSqlRawAsync(
                """INSERT INTO auth."Workspaces" ("Id", "Name", "Status") VALUES (gen_random_uuid(), 'Existing', 'Active')""", ct);
        });

        var error = await Assert.ThrowsAsync<DatabasePreparationException>(() =>
            service.PrepareAsync(Request(database, owner, hangfire: false), CancellationToken.None));
        Assert.Contains("populated database", Assert.Single(error.Problems));
        Assert.Equal(0L, await AdminScalarAsync<long>(database, """SELECT count(*) FROM auth."WorkspaceInstallation" """));
    }

    [PostgresFact]
    public async Task Prepare_HangfireEnabled_GrantsExactlyMappedAndHangfireTables_AndRuntimeWorks()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var owner = await MakeOwnerLoginAsync(database);
        var logger = new CapturingLogger<DatabasePreparationService>();

        await Service(logger).PrepareAsync(Request(database, owner, hangfire: true), CancellationToken.None);

        var expected = MappedTables().Concat(HangfireTables.Select(t => $"hangfire.{t}")).Distinct()
            .ToDictionary(name => name, _ => Dml);
        expected["audit.\"AuditEvents\""] = "INSERT,SELECT";
        expected["auth.\"WorkspaceExchanges\""] = "INSERT,SELECT";
        expected["audit.\"WorkspaceAuditEvents\""] = "INSERT,SELECT";
        expected["auth.\"WorkspaceInstallation\""] = "SELECT";
        expected["auth.\"AssistantWorkspaceUsage\""] = "INSERT,SELECT,UPDATE";
        expected["auth.\"AssistantWorkspacePolicies\""] = "INSERT,SELECT,UPDATE";
        expected["auth.\"AssistantFundingUsage\""] = "INSERT,SELECT,UPDATE";
        expected["auth.\"AssistantWorkspaceKeys\""] = "INSERT,SELECT,UPDATE";
        expected["auth.\"WorkspaceSupportGrants\""] = "INSERT,SELECT";
        expected["hangfire.schema"] = "SELECT";
        if (HasMigrations()) expected["public.\"__EFMigrationsHistory\""] = "SELECT";
        Assert.Equal(expected.OrderBy(p => p.Key, StringComparer.Ordinal),
            (await TablePrivilegesAsync(database)).OrderBy(p => p.Key, StringComparer.Ordinal));
        var sequences = await SequencePrivilegesAsync(database);
        Assert.Contains("hangfire.job_id_seq", sequences.Keys);
        Assert.All(sequences, p => Assert.Equal("SELECT,USAGE", p.Value));
        Assert.Empty(await RuntimeCreatableSchemasAsync(database));

        await WorkspaceDirectorySchema.VerifyRuntimeAsync(database);
        await WorkspaceDirectorySchema.AssertForcedAsync(database);
        await WorkspaceDirectorySchema.AssertAuditForcedAsync(database);
        await WorkspaceDirectorySchema.AssertInvitationsForcedAsync(database);
        AssertRecurringJobRoundTrip(database);
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(owner.Password, StringComparison.Ordinal)
            || e.Values.Any(v => v.Value?.ToString()?.Contains(owner.Password, StringComparison.Ordinal) == true));
    }

    [PostgresFact]
    public async Task Prepare_HangfireDisabled_GrantsOnlyMappedTables_AndInstallsNoHangfireStorage()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var owner = await MakeOwnerLoginAsync(database);

        await Service().PrepareAsync(Request(database, owner, hangfire: false), CancellationToken.None);

        var expected = MappedTables().ToList();
        if (HasMigrations()) expected.Add("public.\"__EFMigrationsHistory\"");
        Assert.Equal(expected.Order(StringComparer.Ordinal),
            (await TablePrivilegesAsync(database)).Keys.Order(StringComparer.Ordinal));
        Assert.Equal(0L, await AdminScalarAsync<long>(database, "SELECT count(*) FROM pg_class WHERE oid = to_regclass('hangfire.job')"));
    }

    [PostgresFact]
    public async Task Prepare_ExtensionPublicReadOnly_AllowsDefaultButRejectsAddedGrants()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var owner = await MakeOwnerLoginAsync(database);
        await AdminExecuteAsync(database, "CREATE EXTENSION pg_stat_statements");

        await Service().PrepareAsync(Request(database, owner, hangfire: false), CancellationToken.None);

        Assert.False(await AdminScalarAsync<bool>(database,
            $"SELECT has_table_privilege('{database.RuntimeRole}', 'public.pg_stat_statements', 'UPDATE')"));
        await AdminExecuteAsync(database, $"GRANT UPDATE ON public.pg_stat_statements TO {database.RuntimeRole}");
        var error = await Assert.ThrowsAsync<DatabasePreparationException>(() =>
            Service().PrepareAsync(Request(database, owner, hangfire: false), CancellationToken.None));
        Assert.Contains(error.Problems, p => p.Contains("must not hold UPDATE on public.pg_stat_statements", StringComparison.Ordinal));
    }

    [PostgresFact]
    public async Task Prepare_MigrationAfterForcedRowSecurity_RefusesSilentPartialUpdate()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var owner = await MakeOwnerLoginAsync(database);
        var request = Request(database, owner, hangfire: false);
        await Service().PrepareAsync(request, CancellationToken.None);
        await AdminExecuteAsync(database, """
            INSERT INTO auth."Workspaces" ("Id", "Name", "Status") VALUES (gen_random_uuid(), 'Original', 'Active')
            """);
        var service = new DatabasePreparationService(new CapturingLogger<DatabasePreparationService>(),
            (context, ct) => context.Database.ExecuteSqlRawAsync("""UPDATE auth."Workspaces" SET "Name" = 'Changed'""", ct));

        var error = await Assert.ThrowsAsync<PostgresException>(() => service.PrepareAsync(request, CancellationToken.None));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        Assert.Equal("Original", await AdminScalarAsync<string>(database, """SELECT "Name" FROM auth."Workspaces" WHERE "Status" = 'Active' """));
        await WorkspaceDirectorySchema.VerifyRuntimeAsync(database);
    }

    [PostgresFact]
    public async Task Prepare_Rerun_ChangesNoPrivilegeOrPolicy()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var owner = await MakeOwnerLoginAsync(database);
        await Service().PrepareAsync(Request(database, owner, hangfire: true), CancellationToken.None);
        var before = await SnapshotAsync(database);

        await Service().PrepareAsync(Request(database, owner, hangfire: true), CancellationToken.None);

        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresTheory]
    [InlineData("REVOKE CONNECT ON DATABASE {database} FROM PUBLIC, {runtime}", "requires CONNECT")]
    [InlineData("ALTER ROLE {runtime} SUPERUSER", "must not be a superuser or hold")]
    [InlineData("ALTER ROLE {runtime} CREATEROLE", "must not be a superuser or hold")]
    [InlineData("ALTER ROLE {runtime} BYPASSRLS", "must not be a superuser or hold")]
    [InlineData("ALTER ROLE {runtime} INHERIT", "must not be a superuser or hold")]
    [InlineData("ALTER ROLE {runtime} CONNECTION LIMIT 0", "must be a login that is valid now")]
    [InlineData("ALTER ROLE {runtime} NOLOGIN", "must be a login that is valid now")]
    [InlineData("ALTER ROLE {runtime} VALID UNTIL '2000-01-01'", "must be a login that is valid now")]
    [InlineData("GRANT {owner} TO {runtime}", "The runtime role must not be a member of test_owner_")]
    [InlineData("ALTER ROLE {owner} BYPASSRLS", "The owner role must not have")]
    [InlineData("GRANT {owner} TO CURRENT_USER WITH ADMIN TRUE, SET TRUE, INHERIT FALSE", "must not be a member of the owner role.")]
    [InlineData("GRANT {owner} TO CURRENT_USER WITH ADMIN TRUE, SET FALSE, INHERIT TRUE", "must not be a member of the owner role.")]
    [InlineData("GRANT pg_monitor TO {owner}", "The owner role must not be a member of pg_monitor.")]
    [InlineData("GRANT {runtime} TO {owner}", "The owner role must not be a member of test_runtime_")]
    [InlineData("GRANT {owner} TO CURRENT_USER", "must not be a member of the owner role.")]
    [InlineData("GRANT CREATE ON SCHEMA public TO {runtime}", "must not create objects in schema public")]
    [InlineData("GRANT CREATE ON SCHEMA public TO PUBLIC", "must not create objects in schema public")]
    [InlineData("GRANT CREATE ON DATABASE {database} TO {runtime}", "must not create objects in the database")]
    [InlineData("CREATE TABLE public.probe (id int); ALTER TABLE public.probe OWNER TO {runtime}", "must not own objects")]
    [InlineData("ALTER DEFAULT PRIVILEGES FOR ROLE {owner} GRANT SELECT ON TABLES TO {runtime}", "Default privileges")]
    [InlineData("ALTER DEFAULT PRIVILEGES FOR ROLE {owner} GRANT SELECT ON TABLES TO pg_monitor",
        "Default privileges of the owner role must not grant future tables in every schema to pg_monitor.")]
    [InlineData("ALTER DEFAULT PRIVILEGES FOR ROLE {owner} GRANT USAGE ON SEQUENCES TO pg_monitor",
        "Default privileges of the owner role must not grant future sequences in every schema to pg_monitor.")]
    [InlineData("ALTER DEFAULT PRIVILEGES FOR ROLE {owner} IN SCHEMA public GRANT INSERT ON TABLES TO pg_monitor",
        "Default privileges of the owner role must not grant future tables in schema public to pg_monitor.")]
    public async Task Prepare_SeparationViolated_RefusesBeforeChangingAnything(string sql, string expected)
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var owner = await MakeOwnerLoginAsync(database);
        await AdminExecuteAsync(database, Substitute(sql, database));

        var error = await Assert.ThrowsAsync<DatabasePreparationException>(() =>
            Service().PrepareAsync(Request(database, owner, hangfire: true), CancellationToken.None));

        Assert.Contains(error.Problems, p => p.Contains(expected, StringComparison.Ordinal));
        Assert.Equal(0L, await AdminScalarAsync<long>(database, "SELECT count(*) FROM pg_namespace WHERE nspname IN ('auth', 'audit', 'hangfire')"));
    }

    [PostgresFact]
    public async Task Prepare_TrustedCreatorAdminOnlyGrant_AllowsManagedProvisioning()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var owner = await MakeOwnerLoginAsync(database);
        await AdminExecuteAsync(database, Substitute(
            "GRANT {owner} TO CURRENT_USER WITH ADMIN TRUE, SET FALSE, INHERIT FALSE", database));

        await Service().PrepareAsync(Request(database, owner, hangfire: false), CancellationToken.None);
        await WorkspaceDirectorySchema.VerifyRuntimeAsync(database);
    }

    [PostgresFact]
    public async Task Prepare_MissingRuntimeRole_Refuses()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var owner = await MakeOwnerLoginAsync(database);

        var error = await Assert.ThrowsAsync<DatabasePreparationException>(() => Service().PrepareAsync(
            new DatabasePreparationRequest(owner.ConnectionString, "missing_runtime_role", true), CancellationToken.None));

        Assert.Equal(["The runtime role does not exist."], error.Problems);
    }

    [PostgresFact]
    public async Task Prepare_RuntimeIsOwner_Refuses()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var owner = await MakeOwnerLoginAsync(database);

        var error = await Assert.ThrowsAsync<DatabasePreparationException>(() => Service().PrepareAsync(
            new DatabasePreparationRequest(owner.ConnectionString, database.OwnerRole, true), CancellationToken.None));

        Assert.Contains("The runtime role must differ from the owner role.", error.Problems);
    }

    [PostgresFact]
    public async Task Prepare_SuperuserOrSwitchedOwner_Refuses()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var switched = new NpgsqlConnectionStringBuilder(database.AdminConnectionString)
        {
            Options = $"-c role={database.OwnerRole}"
        }.ConnectionString;

        var superuser = await Assert.ThrowsAsync<DatabasePreparationException>(() => Service().PrepareAsync(
            new DatabasePreparationRequest(database.AdminConnectionString, database.RuntimeRole, true), CancellationToken.None));
        var setRole = await Assert.ThrowsAsync<DatabasePreparationException>(() => Service().PrepareAsync(
            new DatabasePreparationRequest(switched, database.RuntimeRole, true), CancellationToken.None));

        Assert.Contains("The owner role must not be a superuser.", superuser.Problems);
        Assert.Contains("The owner connection must log in as the owner role itself, without SET ROLE.", setRole.Problems);
    }

    [PostgresFact]
    public async Task Prepare_ConcurrentRun_Refuses()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var owner = await MakeOwnerLoginAsync(database);
        await using var holder = new NpgsqlConnection(owner.ConnectionString);
        await holder.OpenAsync();
        await using (var command = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", holder))
        {
            command.Parameters.AddWithValue("key", DatabasePreparationService.AdvisoryLockKey);
            await command.ExecuteNonQueryAsync();
        }

        var error = await Assert.ThrowsAsync<DatabasePreparationException>(() =>
            Service().PrepareAsync(Request(database, owner, hangfire: true), CancellationToken.None));

        Assert.Equal(["Another database preparation is running."], error.Problems);
    }

    /// <summary>
    /// Drift introduced after a successful run, as the superuser: the rerun refuses at the role separation check,
    /// before migrating or granting, so the privileges and policies stay exactly as the drift left them.
    /// </summary>
    [PostgresTheory]
    [InlineData("CREATE TABLE auth.extra (id int); GRANT SELECT ON auth.extra TO {runtime}",
        "must not hold SELECT on auth.extra")]
    [InlineData("CREATE TABLE public.\"__EFMigrationsHistory_probe\" (id int); GRANT INSERT ON public.\"__EFMigrationsHistory_probe\" TO {runtime}",
        "must not hold INSERT on public.\"__EFMigrationsHistory_probe\"")]
    [InlineData("CREATE TABLE public.secret (a int); GRANT SELECT (a) ON public.secret TO PUBLIC",
        "must not hold column SELECT on public.secret")]
    [InlineData("GRANT SELECT ON auth.\"Users\" TO PUBLIC", "PUBLIC or transferable privileges")]
    [InlineData("GRANT SELECT ON auth.\"Users\" TO {runtime} WITH GRANT OPTION", "PUBLIC or transferable privileges")]
    [InlineData("GRANT UPDATE ON audit.\"AuditEvents\" TO {runtime}", "must not hold UPDATE on audit.\"AuditEvents\"")]
    [InlineData("GRANT DELETE ON audit.\"WorkspaceAuditEvents\" TO {runtime}",
        "must not hold DELETE on audit.\"WorkspaceAuditEvents\"")]
    [InlineData("GRANT DELETE ON auth.\"AssistantWorkspaceUsage\" TO {runtime}",
        "must not hold DELETE on auth.\"AssistantWorkspaceUsage\"")]
    [InlineData("GRANT UPDATE ON auth.\"WorkspaceSupportGrants\" TO {runtime}",
        "must not hold UPDATE on auth.\"WorkspaceSupportGrants\"")]
    [InlineData("GRANT UPDATE (\"StartedAt\") ON auth.\"WorkspaceSupportGrants\" TO {runtime}",
        "must not hold column UPDATE on auth.\"WorkspaceSupportGrants\"")]
    [InlineData("GRANT DELETE ON auth.\"WorkspaceSupportGrants\" TO {runtime}",
        "must not hold DELETE on auth.\"WorkspaceSupportGrants\"")]
    [InlineData("GRANT DELETE ON hangfire.schema TO {runtime}", "must not hold DELETE on hangfire.schema")]
    [InlineData("GRANT TRUNCATE ON auth.\"Users\" TO {runtime}", "must not hold TRUNCATE on auth.\"Users\"")]
    [InlineData("GRANT TRIGGER, REFERENCES ON audit.\"AuditEvents\" TO {runtime}", "must not hold REFERENCES on audit.\"AuditEvents\"")]
    [InlineData("GRANT UPDATE ON SEQUENCE hangfire.job_id_seq TO {runtime}", "must not hold UPDATE on sequence hangfire.job_id_seq")]
    [InlineData("GRANT SELECT ON auth.\"Users\" TO pg_monitor", "Role pg_monitor must not hold SELECT on auth.\"Users\".")]
    [InlineData("GRANT UPDATE ON auth.\"WorkspaceInstallation\" TO pg_monitor",
        "Role pg_monitor must not hold UPDATE on auth.\"WorkspaceInstallation\".")]
    [InlineData("GRANT UPDATE (\"Multiple\") ON auth.\"WorkspaceInstallation\" TO pg_monitor",
        "Role pg_monitor must not hold column UPDATE on auth.\"WorkspaceInstallation\".")]
    [InlineData("GRANT INSERT ON auth.\"Workspaces\" TO pg_monitor", "Role pg_monitor must not hold INSERT on auth.\"Workspaces\".")]
    [InlineData("GRANT DELETE ON hangfire.job TO pg_monitor", "Role pg_monitor must not hold DELETE on hangfire.job.")]
    [InlineData("GRANT UPDATE ON SEQUENCE hangfire.job_id_seq TO pg_monitor",
        "Role pg_monitor must not hold UPDATE on sequence hangfire.job_id_seq.")]
    [InlineData("ALTER DEFAULT PRIVILEGES FOR ROLE {owner} IN SCHEMA auth GRANT UPDATE ON TABLES TO pg_monitor",
        "Default privileges of the owner role must not grant future tables in schema auth to pg_monitor.")]
    [InlineData("ALTER TABLE auth.\"Sessions\" OWNER TO CURRENT_USER", "auth.\"Sessions\" must be owned by the owner role.")]
    [InlineData("ALTER SCHEMA audit OWNER TO CURRENT_USER", "Schema audit must be owned by the owner role.")]
    public async Task Prepare_DriftAfterPreparation_RefusesBeforeChangingAnything(string sql, string expected)
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var owner = await MakeOwnerLoginAsync(database);
        await Service().PrepareAsync(Request(database, owner, hangfire: true), CancellationToken.None);
        await AdminExecuteAsync(database, Substitute(sql, database));
        var drifted = await SnapshotAsync(database);

        var error = await Assert.ThrowsAsync<DatabasePreparationException>(() =>
            Service().PrepareAsync(Request(database, owner, hangfire: true), CancellationToken.None));

        Assert.Contains(error.Problems, p => p.Contains(expected, StringComparison.Ordinal));
        Assert.Equal(drifted, await SnapshotAsync(database));
    }

    /// <summary>
    /// A forbidden grant that appears after the separation check (injected with the schema step): the grants and the
    /// final validation share one transaction, so the refusal commits none of them.
    /// </summary>
    [PostgresFact]
    public async Task Prepare_ForbiddenGrantAfterPreflight_RollsBackEveryGrant()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var owner = await MakeOwnerLoginAsync(database);
        var service = new DatabasePreparationService(new CapturingLogger<DatabasePreparationService>(),
            async (context, ct) =>
            {
                await ApplyTestSchemaAsync(context, ct);
                await AdminExecuteAsync(database, $"GRANT TRUNCATE ON auth.\"Users\" TO {database.RuntimeRole}");
            });

        var error = await Assert.ThrowsAsync<DatabasePreparationException>(() =>
            service.PrepareAsync(Request(database, owner, hangfire: true), CancellationToken.None));

        Assert.Equal(["The runtime role must not hold TRUNCATE on auth.\"Users\"."], error.Problems);
        Assert.Equal(new Dictionary<string, string> { ["auth.\"Users\""] = "TRUNCATE" }, await TablePrivilegesAsync(database));
        Assert.Empty(await SequencePrivilegesAsync(database));
        await WorkspaceDirectorySchema.AssertForcedAsync(database);
        await WorkspaceDirectorySchema.AssertAuditForcedAsync(database);
    }

    /// <summary>
    /// Owner default privileges that appear after the separation check still take effect when the migration creates
    /// the tables: the final validation names both the default and the resulting grants and commits no runtime grant.
    /// </summary>
    [PostgresFact]
    public async Task Prepare_ThirdPartyDefaultPrivilegeAfterPreflight_RefusesWithoutRuntimeGrants()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var owner = await MakeOwnerLoginAsync(database);
        var service = new DatabasePreparationService(new CapturingLogger<DatabasePreparationService>(),
            async (context, ct) =>
            {
                await AdminExecuteAsync(database,
                    $"ALTER DEFAULT PRIVILEGES FOR ROLE {database.OwnerRole} GRANT INSERT, UPDATE ON TABLES TO pg_monitor");
                await ApplyTestSchemaAsync(context, ct);
            });

        var error = await Assert.ThrowsAsync<DatabasePreparationException>(() =>
            service.PrepareAsync(Request(database, owner, hangfire: true), CancellationToken.None));

        Assert.Contains("Default privileges of the owner role must not grant future tables in every schema to pg_monitor.",
            error.Problems);
        Assert.Contains("Role pg_monitor must not hold UPDATE on auth.\"WorkspaceInstallation\".", error.Problems);
        Assert.Contains("Role pg_monitor must not hold INSERT on hangfire.job.", error.Problems);
        Assert.Empty(await TablePrivilegesAsync(database));
        Assert.Empty(await SequencePrivilegesAsync(database));
    }

    /// <summary>
    /// Grants and default privileges that never reach a protected object stay legal: the owner's own default
    /// entries, other roles' defaults, and third-party access to objects outside the application's tables.
    /// </summary>
    [PostgresFact]
    public async Task Prepare_UnrelatedThirdPartyAccess_IsPreserved()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var owner = await MakeOwnerLoginAsync(database);
        await AdminExecuteAsync(database, Substitute("""
            ALTER DEFAULT PRIVILEGES FOR ROLE {owner} REVOKE TRUNCATE ON TABLES FROM {owner};
            ALTER DEFAULT PRIVILEGES FOR ROLE CURRENT_USER GRANT SELECT, INSERT ON TABLES TO pg_monitor;
            CREATE SCHEMA reporting AUTHORIZATION {owner};
            ALTER DEFAULT PRIVILEGES FOR ROLE {owner} IN SCHEMA reporting GRANT SELECT ON TABLES TO pg_monitor;
            """, database));

        await Service().PrepareAsync(Request(database, owner, hangfire: true), CancellationToken.None);
        // After the first run: the template's EnsureCreated fallback skips a database that already has tables.
        await AdminExecuteAsync(database, "CREATE TABLE public.unrelated (id int); GRANT ALL ON public.unrelated TO pg_monitor");
        await Service().PrepareAsync(Request(database, owner, hangfire: true), CancellationToken.None);

        await WorkspaceDirectorySchema.VerifyRuntimeAsync(database);
        Assert.True(await AdminScalarAsync<bool>(database, "SELECT has_table_privilege('pg_monitor', 'public.unrelated', 'UPDATE')"));
        Assert.False(await AdminScalarAsync<bool>(database, "SELECT has_table_privilege('pg_monitor', 'auth.\"Users\"', 'SELECT')"));
    }

    /// <summary>
    /// An offline owner transfer moves tables with ALTER ... OWNER, which rewrites the previous owner's ACL entries to
    /// the new owner, so a transferred table carries no third-party entry and the next preparation accepts it.
    /// </summary>
    [PostgresFact]
    public async Task Prepare_AfterOwnershipRoundTrip_Accepts()
    {
        await using var database = await PostgresRestrictedRoleDatabase.CreateAsync(string.Empty);
        var owner = await MakeOwnerLoginAsync(database);
        await Service().PrepareAsync(Request(database, owner, hangfire: true), CancellationToken.None);
        await AdminExecuteAsync(database, Substitute("""
            ALTER TABLE auth."WorkspaceInstallation" OWNER TO CURRENT_USER;
            ALTER TABLE auth."WorkspaceInstallation" OWNER TO {owner};
            ALTER TABLE auth."Users" OWNER TO CURRENT_USER;
            ALTER TABLE auth."Users" OWNER TO {owner};
            """, database));

        await Service().PrepareAsync(Request(database, owner, hangfire: true), CancellationToken.None);

        await WorkspaceDirectorySchema.VerifyRuntimeAsync(database);
    }

    private static DatabasePreparationService Service(CapturingLogger<DatabasePreparationService>? logger = null) =>
        new(logger ?? new CapturingLogger<DatabasePreparationService>(), ApplyTestSchemaAsync);

    /// <summary>Production migrations when the project has them; the template's model-created schema otherwise.</summary>
    private static async Task ApplyTestSchemaAsync(MyProjectDbContext context, CancellationToken cancellationToken)
    {
        if (context.Database.GetMigrations().Any())
        {
            await DatabasePreparationService.ApplyMigrationsAsync(context, cancellationToken);
            return;
        }
        if (Environment.GetEnvironmentVariable("TEST_REQUIRE_MIGRATIONS") == "1")
        {
            throw new InvalidOperationException("The initialized application must contain EF migrations.");
        }
        await context.Database.EnsureCreatedAsync(cancellationToken);
    }

    private static DatabasePreparationRequest Request(PostgresRestrictedRoleDatabase database, OwnerLogin owner,
        bool hangfire) => new(owner.ConnectionString, database.RuntimeRole, hangfire);

    private sealed record OwnerLogin(string ConnectionString, string Password);

    /// <summary>
    /// Turn the fixture's owner into a login that owns the database, as a production owner would. The fixture drops the
    /// role with the database. The random password exists only in this test.
    /// </summary>
    private static async Task<OwnerLogin> MakeOwnerLoginAsync(PostgresRestrictedRoleDatabase database)
    {
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        await AdminExecuteAsync(database, $"""
            ALTER ROLE {database.OwnerRole} LOGIN PASSWORD '{password}';
            ALTER DATABASE {database.DatabaseName} OWNER TO {database.OwnerRole};
            GRANT CONNECT ON DATABASE {database.DatabaseName} TO {database.OwnerRole};
            """);
        var connectionString = new NpgsqlConnectionStringBuilder(database.AdminConnectionString)
        {
            Username = database.OwnerRole,
            Password = password,
            Pooling = false
        }.ConnectionString;
        return new OwnerLogin(connectionString, password);
    }

    private static string Substitute(string sql, PostgresRestrictedRoleDatabase database) => sql
        .Replace("{runtime}", database.RuntimeRole, StringComparison.Ordinal)
        .Replace("{owner}", database.OwnerRole, StringComparison.Ordinal)
        .Replace("{database}", database.DatabaseName, StringComparison.Ordinal);

    /// <summary>Every EF-mapped table as <c>schema.table</c>, quoted like <c>format('%I.%I')</c>.</summary>
    private static string[] MappedTables()
    {
        using var db = new MyProjectDbContext(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql("Host=127.0.0.1").Options);
        return db.Model.GetRelationalModel().Tables
            .Select(t => Quote(t.Schema ?? "public") + "." + Quote(t.Name)).Distinct().ToArray();
    }

    private static bool HasMigrations()
    {
        using var db = new MyProjectDbContext(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql("Host=127.0.0.1").Options);
        return db.Database.GetMigrations().Any();
    }

    private static string Quote(string identifier)
    {
        using var builder = new NpgsqlCommandBuilder();
        return identifier.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_')
            ? identifier : builder.QuoteIdentifier(identifier);
    }

    /// <summary>The runtime role's effective table privileges, per relation outside the catalogs.</summary>
    private static Task<Dictionary<string, string>> TablePrivilegesAsync(PostgresRestrictedRoleDatabase database) =>
        PrivilegesAsync(database, """
            SELECT format('%I.%I', n.nspname, c.relname), string_agg(p, ',' ORDER BY p)
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace,
                 unnest(ARRAY['SELECT','INSERT','UPDATE','DELETE','TRUNCATE','REFERENCES','TRIGGER','MAINTAIN']) p
            WHERE c.relkind IN ('r','p','v','m','f') AND n.nspname NOT IN ('pg_catalog','information_schema')
              AND n.nspname !~ '^pg_' AND has_table_privilege(@runtime, c.oid, p)
            GROUP BY 1
            """);

    private static Task<Dictionary<string, string>> SequencePrivilegesAsync(PostgresRestrictedRoleDatabase database) =>
        PrivilegesAsync(database, """
            SELECT format('%I.%I', n.nspname, c.relname), string_agg(p, ',' ORDER BY p)
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace, unnest(ARRAY['USAGE','SELECT','UPDATE']) p
            WHERE c.relkind = 'S' AND n.nspname !~ '^pg_' AND has_sequence_privilege(@runtime, c.oid, p)
            GROUP BY 1
            """);

    private static async Task<string[]> RuntimeCreatableSchemasAsync(PostgresRestrictedRoleDatabase database) =>
        (await PrivilegesAsync(database, """
            SELECT nspname::text, 'CREATE' FROM pg_namespace WHERE has_schema_privilege(@runtime, oid, 'CREATE')
            UNION ALL SELECT '(database)', 'CREATE' WHERE has_database_privilege(@runtime, current_database(), 'CREATE')
            """)).Keys.ToArray();

    /// <summary>Table and sequence privileges, explicit ACLs and policies with their definitions, in a stable text form.</summary>
    private static async Task<string> SnapshotAsync(PostgresRestrictedRoleDatabase database)
    {
        var tables = await TablePrivilegesAsync(database);
        var sequences = await SequencePrivilegesAsync(database);
        var policies = await PrivilegesAsync(database, """
            SELECT format('%I.%I', n.nspname, c.relname) || ':' || p.polname,
                   concat_ws('|', p.polcmd, p.polpermissive, pg_get_expr(p.polqual, p.polrelid),
                             pg_get_expr(p.polwithcheck, p.polrelid), obj_description(p.oid, 'pg_policy'))
            FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            """);
        var acls = await PrivilegesAsync(database, """
            SELECT format('%I.%I', n.nspname, c.relname), coalesce(c.relacl::text, '') FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
            UNION ALL SELECT 'schema ' || nspname, coalesce(nspacl::text, '') FROM pg_namespace WHERE nspname !~ '^pg_'
            """);
        return string.Join("\n", new[] { tables, sequences, policies, acls }
            .SelectMany(map => map.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"))
            .Prepend($"tables:{tables.Count} sequences:{sequences.Count}"));
    }

    private static async Task<Dictionary<string, string>> PrivilegesAsync(PostgresRestrictedRoleDatabase database, string sql)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("runtime", database.RuntimeRole);
        await using var reader = await command.ExecuteReaderAsync();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
        {
            result[reader.GetString(0)] = reader.GetString(1);
        }
        return result;
    }

    /// <summary>The runtime login drives Hangfire without preparing the schema: a recurring job, a trigger and a lock.</summary>
    private static void AssertRecurringJobRoundTrip(PostgresRestrictedRoleDatabase database)
    {
        var storage = new PostgreSqlStorage(
            new DataSourceConnectionFactory(database.CreateRuntimeDataSource(builder => builder.MaxPoolSize = 4)),
            new PostgreSqlStorageOptions
            {
                PrepareSchemaIfNecessary = false,
                StartupConnectionMaxRetries = 0,
                AllowDegradedModeWithoutStorage = false
            });
        var manager = new RecurringJobManager(storage);
        manager.AddOrUpdate("preparation-probe", Job.FromExpression(() => HangfireRestrictedRolePostgresTests.Noop()), Cron.Never());
        manager.Trigger("preparation-probe");

        using var connection = storage.GetConnection();
        var job = Assert.Single(connection.GetRecurringJobs());
        Assert.Equal("Enqueued", job.LastJobState);
        using (connection.AcquireDistributedLock("preparation-probe", TimeSpan.FromSeconds(1)))
        {
        }
        manager.RemoveIfExists("preparation-probe");
    }

    private static async Task AdminExecuteAsync(PostgresRestrictedRoleDatabase database, string sql)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> AdminScalarAsync<T>(PostgresRestrictedRoleDatabase database, string sql)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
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
