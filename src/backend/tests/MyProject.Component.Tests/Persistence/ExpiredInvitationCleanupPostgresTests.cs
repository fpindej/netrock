using Microsoft.EntityFrameworkCore;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// The operator-run expired invitation cleanup (<c>src/backend/database/expired-invitation-cleanup.sql</c>) against
/// every forced row security artifact. Only the non-superuser table owner may run it. It removes only invitations
/// expired for more than 24 hours by the database clock, reports a count, and leaves row security, grants and every
/// managed policy exactly as they were, also when it fails after adding its temporary policies.
/// </summary>
public sealed class ExpiredInvitationCleanupPostgresTests
{
    private const string Table = WorkspaceDirectorySchema.InvitationTable;

    private static readonly Lazy<string> CleanupSql = new(() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Postgres", "expired-invitation-cleanup.sql")));

    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _ownerA = Guid.NewGuid();
    private readonly Guid _ownerB = Guid.NewGuid();
    private readonly Guid _membershipA = Guid.NewGuid();
    private readonly Guid _membershipB = Guid.NewGuid();
    private readonly Guid _longExpired = Guid.NewGuid();
    private readonly Guid _pastGrace = Guid.NewGuid();
    private readonly Guid _withinGrace = Guid.NewGuid();
    private readonly Guid _justExpired = Guid.NewGuid();
    private readonly Guid _active = Guid.NewGuid();

    [PostgresFact]
    public async Task Cleanup_AsOwner_RemovesOnlyInvitationsPastGraceAndRestoresPolicies()
    {
        await using var database = await CreateSeededAsync();
        var before = await SnapshotAsync(database);
        Assert.Equal(0L, await OwnerScalarAsync(database, $"SELECT count(*) FROM {Table}"));

        var notices = await RunAsOwnerAsync(database);

        Assert.Equal(["Expired invitation cleanup v1 removed 2 invitation(s)."], notices);
        Assert.Equal(Ids(_withinGrace, _justExpired, _active), await RemainingAsync(database));
        Assert.Equal(before, await SnapshotAsync(database));
        Assert.Equal(0L, await OwnerScalarAsync(database, $"SELECT count(*) FROM {Table}"));
        Assert.Equal(0L, await OwnerScalarAsync(database,
            $"WITH removed AS (DELETE FROM {Table} RETURNING 1) SELECT count(*) FROM removed"));
        await WorkspaceDirectorySchema.AssertInvitationsForcedAsync(database);
        await WorkspaceDirectorySchema.VerifyRuntimeAsync(database);
    }

    [PostgresFact]
    public async Task Cleanup_Rerun_RemovesNothingAndRestoresPolicies()
    {
        await using var database = await CreateSeededAsync();
        await RunAsOwnerAsync(database);
        var before = await SnapshotAsync(database);

        var notices = await RunAsOwnerAsync(database);

        Assert.Equal(["Expired invitation cleanup v1 removed 0 invitation(s)."], notices);
        Assert.Equal(Ids(_withinGrace, _justExpired, _active), await RemainingAsync(database));
        Assert.Equal(before, await SnapshotAsync(database));
        await WorkspaceDirectorySchema.VerifyRuntimeAsync(database);
    }

    [PostgresFact]
    public async Task Cleanup_AsRuntimeLogin_RefusedWithoutChanges()
    {
        await using var database = await CreateSeededAsync();
        var before = await SnapshotAsync(database);

        await using var connection = await database.CreateRuntimeDataSource().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(CleanupSql.Value, connection);
        var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        Assert.Equal(AllSeeded(), await RemainingAsync(database));
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Cleanup_AsSuperuserWithoutOwnerRole_RefusedWithoutChanges()
    {
        // A superuser bypasses row security, so the temporary policies would not bound its deletion.
        await using var database = await CreateSeededAsync();
        var before = await SnapshotAsync(database);

        var error = await Assert.ThrowsAsync<PostgresException>(() => RunAsync(database, role: null));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        Assert.Equal(AllSeeded(), await RemainingAsync(database));
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Cleanup_OwnerExemptFromRowSecurity_RefusedWithoutChanges()
    {
        await using var database = await CreateSeededAsync();
        await ExecuteAdminAsync(database, $"ALTER ROLE {database.OwnerRole} BYPASSRLS");
        var before = await SnapshotAsync(database);

        var error = await Assert.ThrowsAsync<PostgresException>(() => RunAsOwnerAsync(database));

        Assert.Equal(PostgresErrorCodes.ObjectNotInPrerequisiteState, error.SqlState);
        Assert.Equal(AllSeeded(), await RemainingAsync(database));
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Cleanup_BusyTable_TimesOutWithoutChangesAndCanRetry()
    {
        await using var database = await CreateSeededAsync();
        var before = await SnapshotAsync(database);
        await using var reader = new NpgsqlConnection(database.AdminConnectionString);
        await reader.OpenAsync();
        await using var transaction = await reader.BeginTransactionAsync();
        await using var command = new NpgsqlCommand($"LOCK TABLE {Table} IN ACCESS SHARE MODE", reader, transaction);
        await command.ExecuteNonQueryAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => RunAsOwnerAsync(database));
        Assert.Equal(PostgresErrorCodes.LockNotAvailable, error.SqlState);
        await transaction.RollbackAsync();

        Assert.Equal(AllSeeded(), await RemainingAsync(database));
        Assert.Equal(before, await SnapshotAsync(database));
        await RunAsOwnerAsync(database);
        Assert.Equal(Ids(_withinGrace, _justExpired, _active), await RemainingAsync(database));
        Assert.Equal(before, await SnapshotAsync(database));
        await WorkspaceDirectorySchema.VerifyRuntimeAsync(database);
    }

    [PostgresFact]
    public async Task Cleanup_FailureAfterTemporaryPolicies_RollsBackDeletionAndPolicies()
    {
        await using var database = await CreateSeededAsync();
        await ExecuteAdminAsync(database, $"""
            CREATE FUNCTION {PostgresRestrictedRoleDatabase.Schema}.refuse_invitation_delete() RETURNS trigger
                LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'synthetic failure'; END $$;
            CREATE TRIGGER refuse_delete BEFORE DELETE ON {Table}
                FOR EACH ROW EXECUTE FUNCTION {PostgresRestrictedRoleDatabase.Schema}.refuse_invitation_delete();
            """);
        var before = await SnapshotAsync(database);

        var error = await Assert.ThrowsAsync<PostgresException>(() => RunAsOwnerAsync(database));

        Assert.Equal(PostgresErrorCodes.RaiseException, error.SqlState);
        Assert.Equal(AllSeeded(), await RemainingAsync(database));
        Assert.Equal(before, await SnapshotAsync(database));
        await WorkspaceDirectorySchema.VerifyRuntimeAsync(database);
    }

    [PostgresFact]
    public async Task Cleanup_WidenedManagedPolicy_RefusedWithoutChanges()
    {
        // The definitions are the runtime check's to verify. A managed policy that shows the owner more than the
        // eligible rows still fails the count check, and the fixed predicate bounds the deletion regardless.
        await using var database = await CreateSeededAsync();
        await ExecuteAdminAsync(database, $"ALTER POLICY tenant_read ON {Table} USING (true)");
        var before = await SnapshotAsync(database);

        var error = await Assert.ThrowsAsync<PostgresException>(() => RunAsOwnerAsync(database));

        Assert.Equal(PostgresErrorCodes.InternalError, error.SqlState);
        Assert.Equal(AllSeeded(), await RemainingAsync(database));
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresTheory]
    [InlineData($"ALTER TABLE {Table} NO FORCE ROW LEVEL SECURITY")]
    [InlineData($"ALTER TABLE {Table} DISABLE ROW LEVEL SECURITY")]
    [InlineData($"CREATE POLICY narrow ON {Table} AS RESTRICTIVE USING (false)")]
    [InlineData($"CREATE POLICY open ON {Table} FOR SELECT USING (true)")]
    [InlineData($"CREATE POLICY expired_cleanup_read ON {Table} FOR SELECT USING (true)")]
    [InlineData($"DROP POLICY tenant_remove ON {Table}")]
    [InlineData($"COMMENT ON POLICY tenant_read ON {Table} IS 'workspace-invitation-row-security v2'")]
    public async Task Cleanup_UnexpectedTable_RefusedWithoutChanges(string drift)
    {
        await using var database = await CreateSeededAsync();
        await ExecuteAdminAsync(database, drift);
        var before = await SnapshotAsync(database);

        var error = await Assert.ThrowsAsync<PostgresException>(() => RunAsOwnerAsync(database));

        Assert.Equal(PostgresErrorCodes.ObjectNotInPrerequisiteState, error.SqlState);
        Assert.Equal(AllSeeded(), await RemainingAsync(database));
        Assert.Equal(before, await SnapshotAsync(database));
    }

    private Guid[] AllSeeded() => Ids(_longExpired, _pastGrace, _withinGrace, _justExpired, _active);

    private static Guid[] Ids(params Guid[] ids) => [.. ids.Order()];

    /// <summary>
    /// Two workspaces with synthetic invitations whose deadlines are set from the database clock, hours away from the
    /// cutoff on either side: two past the 24-hour grace, two expired within it and one still pending.
    /// </summary>
    private async Task<PostgresRestrictedRoleDatabase> CreateSeededAsync()
    {
        var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        try
        {
            await using (var db = new MyProjectDbContext(new DbContextOptionsBuilder<MyProjectDbContext>()
                .UseNpgsql(database.AdminConnectionString).Options))
            {
                db.AddRange(
                    new ApplicationUser { Id = _ownerA, UserName = "owner-a", EmailConfirmed = true, SecurityStamp = "test" },
                    new ApplicationUser { Id = _ownerB, UserName = "owner-b", EmailConfirmed = true, SecurityStamp = "test" },
                    new WorkspaceInstallation { DefaultWorkspaceId = _a, Multiple = true },
                    new Workspace { Id = _a, Name = "A", Status = WorkspaceStatus.Active },
                    new Workspace { Id = _b, Name = "B", Status = WorkspaceStatus.Active },
                    new WorkspaceMembership { TenantId = _a, Id = _membershipA, UserId = _ownerA, IsOwner = true },
                    new WorkspaceMembership { TenantId = _b, Id = _membershipB, UserId = _ownerB, IsOwner = true });
                await db.SaveChangesAsync();
            }

            await ExecuteAdminAsync(database, $"""
                INSERT INTO {Table} ("TenantId", "Id", "NormalizedEmail", "InviterMembershipId", "WorkspaceName",
                    "CreatedAt", "ExpiresAt", "RecipientUserId")
                SELECT tenant, id, email, inviter, 'Synthetic', now() + expires - interval '72 hours', now() + expires,
                       CASE WHEN tenant = '{_a}' THEN '{_ownerB}'::uuid END
                FROM (VALUES
                    ('{_a}'::uuid, '{_longExpired}'::uuid, 'LONG@EXAMPLE.TEST', '{_membershipA}'::uuid, interval '-30 days'),
                    ('{_b}', '{_pastGrace}', 'PAST@EXAMPLE.TEST', '{_membershipB}', interval '-26 hours'),
                    ('{_b}', '{_withinGrace}', 'GRACE@EXAMPLE.TEST', '{_membershipB}', interval '-22 hours'),
                    ('{_b}', '{_justExpired}', 'RECENT@EXAMPLE.TEST', '{_membershipB}', interval '-1 hour'),
                    ('{_a}', '{_active}', 'PENDING@EXAMPLE.TEST', '{_membershipA}', interval '48 hours')
                ) AS seed(tenant, id, email, inviter, expires)
                """);
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private static Task<List<string>> RunAsOwnerAsync(PostgresRestrictedRoleDatabase database) =>
        RunAsync(database, database.OwnerRole);

    /// <summary>
    /// Run the exact file as one command on a dedicated connection, as <paramref name="role"/> or the superuser login
    /// when null, the way an operator's psql session would. Returns the notices it raised.
    /// </summary>
    private static async Task<List<string>> RunAsync(PostgresRestrictedRoleDatabase database, string? role)
    {
        await using var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(database.AdminConnectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        var notices = new List<string>();
        connection.Notice += (_, e) => notices.Add(e.Notice.MessageText);
        if (role is not null)
        {
            await using var setup = new NpgsqlCommand($"SET ROLE {role}", connection);
            await setup.ExecuteNonQueryAsync();
        }

        await using var command = new NpgsqlCommand(CleanupSql.Value, connection);
        await command.ExecuteNonQueryAsync();
        return notices;
    }

    /// <summary>One value read as the table owner, subject to forced row security, with no scope bound.</summary>
    private static async Task<long> OwnerScalarAsync(PostgresRestrictedRoleDatabase database, string sql)
    {
        await using var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(database.AdminConnectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"SET ROLE {database.OwnerRole}; {sql}", connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Committed invitation IDs, read by the superuser login, which bypasses row security.</summary>
    private static async Task<Guid[]> RemainingAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"""SELECT "Id" FROM {Table}""", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<Guid>();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetGuid(0));
        }
        return [.. ids.Order()];
    }

    /// <summary>Row security flags, grants and every policy on the invitation table with its OID, roles, definition and marker.</summary>
    private static async Task<string> SnapshotAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT concat_ws(E'\n', c.relrowsecurity::text, c.relforcerowsecurity::text, c.relacl::text,
                (SELECT string_agg(concat_ws('|', p.oid::text, p.polname, p.polcmd::text, p.polpermissive::text,
                        p.polroles::text, pg_get_expr(p.polqual, p.polrelid), pg_get_expr(p.polwithcheck, p.polrelid),
                        obj_description(p.oid, 'pg_policy')), E'\n' ORDER BY p.polname)
                 FROM pg_policy p WHERE p.polrelid = c.oid))
            FROM pg_class c WHERE c.oid = '{Table.Trim()}'::regclass
            """, connection);
        return await command.ExecuteScalarAsync() as string
            ?? throw new InvalidOperationException("The invitation table is missing.");
    }

    private static async Task ExecuteAdminAsync(PostgresRestrictedRoleDatabase database, string sql)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
