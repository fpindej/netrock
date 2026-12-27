using System.Data;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Shared;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// Prospective row security on the real workspace directory. The schema is the application's own EF model, created
/// by a non-superuser owner, and every directory table is forced under test-only policies. A restricted login runs
/// the production <see cref="AccountMembershipGuard"/> and <c>ReadWorkspaceAuthorityAsync</c> through EF with
/// exactly one transaction-local scope: <c>app.tenant_id</c> for workspace work or <c>app.account_id</c> for
/// account work. Neither or both deny everything. No production code enables these policies.
/// </summary>
public sealed class WorkspaceDirectoryRowSecurityPostgresTests
{
    private const string TenantSetting = "app.tenant_id";
    private const string AccountSetting = "app.account_id";

    // Test-only policies. Each scope function yields NULL unless its setting is the only one set, so every permissive
    // policy carries the exclusivity itself. Membership policies never read Workspaces, so the workspace account
    // policy's one-way EXISTS cannot recurse. The account lock policy lets the guard's FOR UPDATE see every own
    // membership while WITH CHECK (false) refuses every real update.
    private const string Policies = """
        CREATE FUNCTION app.tenant_scope() RETURNS uuid LANGUAGE sql STABLE AS $$
            SELECT NULLIF(current_setting('app.tenant_id', true), '')::uuid
            WHERE NULLIF(current_setting('app.account_id', true), '') IS NULL $$;
        CREATE FUNCTION app.account_scope() RETURNS uuid LANGUAGE sql STABLE AS $$
            SELECT NULLIF(current_setting('app.account_id', true), '')::uuid
            WHERE NULLIF(current_setting('app.tenant_id', true), '') IS NULL $$;

        ALTER TABLE auth."Workspaces" ENABLE ROW LEVEL SECURITY;
        ALTER TABLE auth."Workspaces" FORCE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON auth."Workspaces"
            USING ("Id" = app.tenant_scope()) WITH CHECK ("Id" = app.tenant_scope());
        CREATE POLICY account_member ON auth."Workspaces" FOR SELECT
            USING (EXISTS (SELECT 1 FROM auth."WorkspaceMemberships" m
                           WHERE m."TenantId" = "Workspaces"."Id" AND m."UserId" = app.account_scope()));

        ALTER TABLE auth."WorkspaceMemberships" ENABLE ROW LEVEL SECURITY;
        ALTER TABLE auth."WorkspaceMemberships" FORCE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON auth."WorkspaceMemberships"
            USING ("TenantId" = app.tenant_scope()) WITH CHECK ("TenantId" = app.tenant_scope());
        CREATE POLICY account_read ON auth."WorkspaceMemberships" FOR SELECT
            USING ("UserId" = app.account_scope());
        CREATE POLICY account_lock ON auth."WorkspaceMemberships" FOR UPDATE
            USING ("UserId" = app.account_scope()) WITH CHECK (false);
        CREATE POLICY account_leave ON auth."WorkspaceMemberships" FOR DELETE
            USING ("UserId" = app.account_scope() AND NOT "Owner");

        ALTER TABLE auth."WorkspaceRoles" ENABLE ROW LEVEL SECURITY;
        ALTER TABLE auth."WorkspaceRoles" FORCE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON auth."WorkspaceRoles"
            USING ("TenantId" = app.tenant_scope()) WITH CHECK ("TenantId" = app.tenant_scope());

        ALTER TABLE auth."WorkspaceRoleAssignments" ENABLE ROW LEVEL SECURITY;
        ALTER TABLE auth."WorkspaceRoleAssignments" FORCE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON auth."WorkspaceRoleAssignments"
            USING ("TenantId" = app.tenant_scope()) WITH CHECK ("TenantId" = app.tenant_scope());

        ALTER TABLE auth."WorkspaceRolePermissions" ENABLE ROW LEVEL SECURITY;
        ALTER TABLE auth."WorkspaceRolePermissions" FORCE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON auth."WorkspaceRolePermissions"
            USING ("TenantId" = app.tenant_scope()) WITH CHECK ("TenantId" = app.tenant_scope());
        """;

    private static readonly string[] DirectoryTables =
        ["Workspaces", "WorkspaceMemberships", "WorkspaceRoles", "WorkspaceRoleAssignments", "WorkspaceRolePermissions"];

    private static readonly Lazy<(string Sql, string[] Schemas)> ApplicationSchema = new(() =>
    {
        // Never connects: the script and schema list come from the application's EF model.
        using var db = new MyProjectDbContext(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql("Host=127.0.0.1").Options);
        var schemas = db.Model.GetEntityTypes().Select(e => e.GetSchema()).OfType<string>().Distinct().ToArray();
        return (db.Database.GenerateCreateScript() + Policies, schemas);
    });

    private static readonly Error OwnerError = new("test_owner", "Transfer ownership first.");

    private readonly Guid _member = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _c = Guid.NewGuid();

    // Shared across workspaces on purpose, so a predicate that drops TenantId would leak.
    private readonly Guid _membershipId = Guid.NewGuid();
    private readonly Guid _roleId = Guid.NewGuid();

    private sealed record Membership(Guid TenantId, Guid Id, Guid UserId, bool Owner, bool Suspended);

    private sealed record Assignment(Guid TenantId, Guid MembershipId);

    [PostgresFact]
    public async Task GeneratedDirectory_EveryTable_IsOwnedByOwnerRoleAndForced()
    {
        await using var database = await CreateAsync();
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT c.relname::text, pg_get_userbyid(c.relowner)::text, c.relrowsecurity, c.relforcerowsecurity
            FROM pg_class c WHERE c.relnamespace = 'auth'::regnamespace AND c.relname = ANY (@tables)
            ORDER BY c.relname COLLATE "C"
            """, connection);
        command.Parameters.AddWithValue("tables", DirectoryTables);
        await using var reader = await command.ExecuteReaderAsync();

        var tables = new List<string>();
        while (await reader.ReadAsync())
        {
            tables.Add(reader.GetString(0));
            Assert.Equal(database.OwnerRole, reader.GetString(1));
            Assert.True(reader.GetBoolean(2));
            Assert.True(reader.GetBoolean(3));
        }
        Assert.Equal(DirectoryTables.Order(StringComparer.Ordinal), tables);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NeitherOrBothScopes_HideMemberships_ButForeignKeyPreventsAccountDeletion(bool both)
    {
        await using var database = await CreateSeededAsync(memberOwnsA: true);
        var runtime = database.CreateRuntimeDataSource();
        var before = await CommittedAsync(database);

        await using (var db = Runtime(runtime))
        {
            await using var transaction = await BeginAsync(db, both ? _a : null, both ? _member : null);
            Assert.Equal(new[] { 0, 0, 0, 0, 0 }, await CountsAsync(db));
            Assert.Null(await db.ReadWorkspaceAuthorityAsync(_member, TenantScope.ForTenant(_a)));

            // The guard sees no memberships here. Even if it allows deletion, the account FK must stop it.
            var guard = new AccountMembershipGuard(db);
            var result = await guard.RemoveForAccountDeletionAsync(_member, OwnerError);
            Assert.True(result.IsSuccess);
            var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                db.Users.Where(u => u.Id == _member).ExecuteDeleteAsync());
            Assert.Equal(PostgresErrorCodes.RestrictViolation, failure.SqlState);
            Assert.Equal("FK_WorkspaceMemberships_Users_UserId", failure.ConstraintName);
            await transaction.RollbackAsync();
        }

        var error = await RejectAsync(runtime, both ? _a : null, both ? _member : null,
            $"""INSERT INTO auth."Workspaces" ("Id", "Name", "Status") VALUES ('{Guid.NewGuid()}', 'x', 'Active')""");
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        Assert.Equal(before, await CommittedAsync(database));
    }

    [PostgresFact]
    public async Task AccountScope_ListsOwnWorkspacesAndMembershipsThroughMembership_WithoutAnyGrants()
    {
        await using var database = await CreateSeededAsync(memberOwnsA: true);
        var runtime = database.CreateRuntimeDataSource();
        var before = await CommittedAsync(database);

        await using (var db = Runtime(runtime))
        {
            await using var transaction = await BeginAsync(db, null, _member);
            var expected = new[] { _a, _b }.Order().ToList();
            Assert.Equal(expected, (await db.Set<Workspace>().Select(w => w.Id).ToListAsync()).Order());
            var own = await db.Set<WorkspaceMembership>().Select(m => new { m.TenantId, m.UserId, m.IsOwner }).ToListAsync();
            Assert.All(own, m => Assert.Equal(_member, m.UserId));
            Assert.Equal(expected, own.Select(m => m.TenantId).Order());
            Assert.True(Assert.Single(own, m => m.TenantId == _a).IsOwner);
            Assert.Equal(new[] { 2, 2, 0, 0, 0 }, await CountsAsync(db));

            // Pinned: account scope sees the membership and workspace but no grants, so the reader returns a
            // roleless authority rather than null. Authority reads must run under tenant scope.
            var authority = await db.ReadWorkspaceAuthorityAsync(_member, TenantScope.ForTenant(_a));
            Assert.NotNull(authority);
            Assert.True(authority.IsOwner);
            Assert.Empty(authority.RoleIds);
            Assert.False(authority.HasPermission(_a, _member, _membershipId, AppPermissions.Roles.View));
        }

        foreach (var sql in new[]
                 {
                     $"""UPDATE auth."WorkspaceMemberships" SET "Owner" = false WHERE "UserId" = '{_member}'""",
                     $"""UPDATE auth."WorkspaceMemberships" SET "Suspended" = true WHERE "TenantId" = '{_b}'""",
                     $"""
                      INSERT INTO auth."WorkspaceMemberships" ("TenantId", "Id", "UserId", "Owner", "Suspended")
                      VALUES ('{_c}', '{Guid.NewGuid()}', '{_member}', false, false)
                      """,
                     $"""
                      INSERT INTO auth."WorkspaceRoleAssignments" ("TenantId", "MembershipId", "RoleId")
                      VALUES ('{_b}', '{_membershipId}', '{_roleId}')
                      """
                 })
        {
            var error = await RejectAsync(runtime, null, _member, sql);
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        }
        Assert.Equal(before, await CommittedAsync(database));
    }

    [PostgresFact]
    public async Task AccountGuard_SuspendedOwner_IsSeenAndRefusedWithoutChanges()
    {
        await using var database = await CreateSeededAsync(memberOwnsA: true, memberSuspendedInA: true);
        var runtime = database.CreateRuntimeDataSource();
        var before = await CommittedAsync(database);

        await using (var db = Runtime(runtime))
        {
            await using var transaction = await BeginAsync(db, null, _member);
            var result = await new AccountMembershipGuard(db).RemoveForAccountDeletionAsync(_member, OwnerError);

            Assert.True(result.IsFailure);
            Assert.Equal(OwnerError, result.Error);
            await transaction.CommitAsync();
        }

        Assert.Equal(before, await CommittedAsync(database));
    }

    [PostgresFact]
    public async Task AccountGuard_NonOwner_RemovesOwnMembershipsAndCascadesInvisibleAssignments()
    {
        await using var database = await CreateSeededAsync(memberOwnsA: false);
        var runtime = database.CreateRuntimeDataSource();
        var before = await CommittedAsync(database);

        await using (var db = Runtime(runtime))
        {
            await using var transaction = await BeginAsync(db, null, _member);
            var result = await new AccountMembershipGuard(db).RemoveForAccountDeletionAsync(_member, OwnerError);

            Assert.True(result.IsSuccess);
            Assert.Equal(1, await db.Users.Where(u => u.Id == _member).ExecuteDeleteAsync());
            await transaction.CommitAsync();
        }

        await using var verify = Admin(database);
        Assert.Equal(_other, await verify.Users.Select(u => u.Id).SingleAsync());
        // The cascade reaches assignments invisible to the account scope.
        var after = await CommittedAsync(database);
        Assert.Equal(before.Memberships.Where(m => m.UserId != _member), after.Memberships);
        Assert.Equal(before.Assignments.Where(a => a.MembershipId != _membershipId), after.Assignments);
        Assert.Equal(before.Roles, after.Roles);
    }

    [PostgresFact]
    public async Task AccountScope_UnfilteredDelete_LeavesOwnedAndUnrelatedMemberships()
    {
        await using var database = await CreateSeededAsync(memberOwnsA: true);
        var runtime = database.CreateRuntimeDataSource();
        var before = await CommittedAsync(database);

        await using (var db = Runtime(runtime))
        {
            await using var transaction = await BeginAsync(db, null, _member);
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync("""DELETE FROM auth."WorkspaceMemberships" """));
            Assert.Equal(0, await db.Database.ExecuteSqlRawAsync("""DELETE FROM auth."Workspaces" """));
            await transaction.CommitAsync();
        }

        var after = await CommittedAsync(database);
        Assert.Equal(before.Memberships.Where(m => m.TenantId != _b || m.UserId != _member), after.Memberships);
        Assert.Contains(new Membership(_a, _membershipId, _member, true, false), after.Memberships);
        Assert.Equal(before.Assignments.Where(a => a.TenantId != _b || a.MembershipId != _membershipId), after.Assignments);
    }

    [PostgresFact]
    public async Task TenantScope_ForeignWrites_FailWithoutChangingEitherDirectory()
    {
        await using var database = await CreateSeededAsync(memberOwnsA: true);
        var runtime = database.CreateRuntimeDataSource();
        var before = await CommittedAsync(database);

        await using (var db = Runtime(runtime))
        {
            await using var transaction = await BeginAsync(db, _a, null);
            Assert.Equal(0, await db.Database.ExecuteSqlAsync(
                $"""UPDATE auth."WorkspaceMemberships" SET "Owner" = true WHERE "TenantId" = {_b}"""));
            Assert.Equal(0, await db.Database.ExecuteSqlAsync(
                $"""DELETE FROM auth."WorkspaceRoleAssignments" WHERE "TenantId" = {_b}"""));
            await transaction.CommitAsync();
        }

        // Valid account and workspace, no existing membership for this pair.
        var error = await RejectAsync(runtime, _a, null, $"""
            INSERT INTO auth."WorkspaceMemberships" ("TenantId", "Id", "UserId", "Owner", "Suspended")
            VALUES ('{_b}', '{Guid.NewGuid()}', '{_other}', false, false)
            """);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        Assert.Equal(before, await CommittedAsync(database));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TenantScope_WorkspaceAuthority_NeverCrossesTenant(bool scopeA)
    {
        await using var database = await CreateSeededAsync(memberOwnsA: true);
        var (tenant, foreign, permission, foreignPermission) = scopeA
            ? (_a, _b, AppPermissions.Roles.View, AppPermissions.Assistant.Use)
            : (_b, _a, AppPermissions.Assistant.Use, AppPermissions.Roles.View);

        await using var db = Runtime(database.CreateRuntimeDataSource());
        await using var transaction = await BeginAsync(db, tenant, null);

        var authority = await db.ReadWorkspaceAuthorityAsync(_member, TenantScope.ForTenant(tenant));
        Assert.NotNull(authority);
        Assert.Equal(_membershipId, authority.MembershipId);
        Assert.Equal(scopeA, authority.IsOwner);
        Assert.Equal(_roleId, Assert.Single(authority.RoleIds));
        Assert.True(authority.HasPermission(tenant, _member, _membershipId, permission));
        Assert.False(authority.HasPermission(tenant, _member, _membershipId, foreignPermission));
        Assert.Null(await db.ReadWorkspaceAuthorityAsync(_member, TenantScope.ForTenant(foreign)));
        Assert.Equal(tenant, await db.Set<Workspace>().Select(w => w.Id).SingleAsync());
        Assert.Equal(0, await db.Set<WorkspaceRolePermission>().CountAsync(p => p.TenantId == foreign));
    }

    private static Task<PostgresRestrictedRoleDatabase> CreateAsync() =>
        PostgresRestrictedRoleDatabase.CreateAsync(ApplicationSchema.Value.Sql, ApplicationSchema.Value.Schemas);

    /// <summary>
    /// A: the member (owner or not) and the other account, both holding the A role. B: the member with the B role,
    /// under the same membership and role ids as in A. C: the other account only.
    /// </summary>
    private async Task<PostgresRestrictedRoleDatabase> CreateSeededAsync(bool memberOwnsA, bool memberSuspendedInA = false)
    {
        var database = await CreateAsync();
        try
        {
            await using var db = Admin(database);
            db.AddRange(
                new ApplicationUser { Id = _member, UserName = "member", SecurityStamp = "test" },
                new ApplicationUser { Id = _other, UserName = "other", SecurityStamp = "test" });
            foreach (var (tenant, permission) in new[] { (_a, AppPermissions.Roles.View), (_b, AppPermissions.Assistant.Use) })
            {
                db.AddRange(
                    new WorkspaceRole { TenantId = tenant, Id = _roleId, Name = "Support", NormalizedName = "SUPPORT", Rank = 10 },
                    new WorkspaceRolePermission { TenantId = tenant, RoleId = _roleId, Permission = permission },
                    new WorkspaceRoleAssignment { TenantId = tenant, MembershipId = _membershipId, RoleId = _roleId });
            }
            var otherInA = Guid.NewGuid();
            db.AddRange(
                new Workspace { Id = _a, Name = "A", Status = WorkspaceStatus.Active },
                new Workspace { Id = _b, Name = "B", Status = WorkspaceStatus.Active },
                new Workspace { Id = _c, Name = "C", Status = WorkspaceStatus.Active },
                new WorkspaceMembership
                {
                    TenantId = _a,
                    Id = _membershipId,
                    UserId = _member,
                    IsOwner = memberOwnsA,
                    IsSuspended = memberSuspendedInA
                },
                new WorkspaceMembership { TenantId = _a, Id = otherInA, UserId = _other, IsOwner = !memberOwnsA },
                new WorkspaceMembership { TenantId = _b, Id = _membershipId, UserId = _member },
                new WorkspaceMembership { TenantId = _c, Id = Guid.NewGuid(), UserId = _other, IsOwner = true },
                new WorkspaceRoleAssignment { TenantId = _a, MembershipId = otherInA, RoleId = _roleId });
            await db.SaveChangesAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    // The superuser connection bypasses row security, for seeding and for reading committed state.
    private static MyProjectDbContext Admin(PostgresRestrictedRoleDatabase database) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(database.AdminConnectionString).Options);

    // No retrying execution strategy, which would refuse the user-initiated transaction.
    private static MyProjectDbContext Runtime(NpgsqlDataSource runtime) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(runtime).Options);

    private static async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> BeginAsync(
        MyProjectDbContext db, Guid? tenant, Guid? account)
    {
        var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        if (tenant is { } tenantId)
        {
            await db.Database.ExecuteSqlAsync($"SELECT set_config({TenantSetting}, {tenantId.ToString()}, true)");
        }
        if (account is { } accountId)
        {
            await db.Database.ExecuteSqlAsync($"SELECT set_config({AccountSetting}, {accountId.ToString()}, true)");
        }
        return transaction;
    }

    private static async Task<PostgresException> RejectAsync(NpgsqlDataSource runtime, Guid? tenant, Guid? account,
        string sql)
    {
        await using var db = Runtime(runtime);
        await using var transaction = await BeginAsync(db, tenant, account);
        return await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(sql));
    }

    private static async Task<int[]> CountsAsync(MyProjectDbContext db) =>
    [
        await db.Set<Workspace>().CountAsync(),
        await db.Set<WorkspaceMembership>().CountAsync(),
        await db.Set<WorkspaceRole>().CountAsync(),
        await db.Set<WorkspaceRoleAssignment>().CountAsync(),
        await db.Set<WorkspaceRolePermission>().CountAsync()
    ];

    private sealed record Committed(List<Membership> Memberships, List<Assignment> Assignments, List<Guid> Roles)
    {
        public bool Equals(Committed? other) =>
            other is not null && Memberships.SequenceEqual(other.Memberships)
            && Assignments.SequenceEqual(other.Assignments) && Roles.SequenceEqual(other.Roles);

        public override int GetHashCode() => Memberships.Count;
    }

    private static async Task<Committed> CommittedAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var db = Admin(database);
        var memberships = await db.Set<WorkspaceMembership>().OrderBy(m => m.TenantId).ThenBy(m => m.Id)
            .Select(m => new Membership(m.TenantId, m.Id, m.UserId, m.IsOwner, m.IsSuspended)).ToListAsync();
        var assignments = await db.Set<WorkspaceRoleAssignment>().OrderBy(a => a.TenantId).ThenBy(a => a.MembershipId)
            .Select(a => new Assignment(a.TenantId, a.MembershipId)).ToListAsync();
        var roles = await db.Set<WorkspaceRole>().OrderBy(r => r.TenantId).Select(r => r.TenantId).ToListAsync();
        return new Committed(memberships, assignments, roles);
    }
}
