using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using MyProject.Application.Features.Audit;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Shared;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// Row security on the real workspace directory. The schema is the application's own EF model, created
/// by a non-superuser owner, and every directory table is forced by the owner-applied row security artifact. A
/// restricted login runs the production <see cref="AccountMembershipGuard"/> and <c>ReadWorkspaceAuthorityAsync</c>
/// through EF with exactly one transaction-local scope: <c>app.tenant_id</c> for workspace work or
/// <c>app.account_id</c> for account work. Neither or both deny everything.
/// </summary>
public sealed class WorkspaceDirectoryRowSecurityPostgresTests
{
    private const string TenantSetting = "app.tenant_id";
    private const string AccountSetting = "app.account_id";

    private static readonly Error OwnerError = new("test_owner", "Transfer ownership first.");

    private readonly Guid _member = Guid.NewGuid();
    private readonly Guid _ownerB = Guid.NewGuid();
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
    public async Task OwnerOffers_GiveOnlyTheNomineeAReadOnlySnapshot_NotMembershipOrAccess()
    {
        await using var database = await CreateSeededAsync(memberOwnsA: true);
        var nominee = Guid.NewGuid();
        var offerId = Guid.NewGuid();
        await using (var admin = Admin(database))
        {
            admin.Add(new ApplicationUser { Id = nominee, UserName = "nominee", EmailConfirmed = true });
            admin.Add(new AuditEvent { Id = offerId, Action = "OwnerNominated", CreatedAt = DateTime.UtcNow });
            admin.Add(new WorkspaceOwnerOffer
            {
                TenantId = _c,
                Id = offerId,
                UserId = nominee,
                ExpectedRevocationId = null,
                Kind = OwnerOfferKind.Recovery,
                WorkspaceName = "C",
                ExpiresAt = DateTime.UtcNow.AddDays(1)
            });
            await admin.SaveChangesAsync();
        }

        await using var db = Runtime(database.CreateRuntimeDataSource());
        foreach (var (tenant, account) in new (Guid?, Guid?)[] { (null, null), (_a, null), (_c, null), (_c, nominee), (null, _other) })
        {
            await using var denied = await BeginAsync(db, tenant, account);
            Assert.Empty(await db.Set<WorkspaceOwnerOffer>().ToListAsync());
            Assert.Equal(0, await db.Set<WorkspaceOwnerOffer>().ExecuteDeleteAsync());
        }

        await using (var readWrite = await db.Database.BeginTransactionAsync())
        {
            await DirectoryTransaction.BindPlatformReadAsync(db, _other, CancellationToken.None);
            Assert.Empty(await db.Set<Workspace>().ToListAsync());
            Assert.Empty(await db.Set<WorkspaceOwnerOffer>().ToListAsync());
        }
        await using (var catalog = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead))
        {
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
            await DirectoryTransaction.BindPlatformReadAsync(db, _other, CancellationToken.None);
            Assert.Equal(3, await db.Set<Workspace>().CountAsync());
            Assert.Equal(offerId, await db.Set<WorkspaceOwnerOffer>().Select(o => o.Id).SingleAsync());
            Assert.Empty(await db.Set<WorkspaceMembership>().ToListAsync());
            Assert.Empty(await db.Set<WorkspaceRole>().ToListAsync());
            Assert.Empty(await db.Set<WorkspaceRoleAssignment>().ToListAsync());
            Assert.Empty(await db.Set<WorkspaceRolePermission>().ToListAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DirectoryTransaction.BindWorkspaceAsync(db, _c, CancellationToken.None));
            await db.Database.ExecuteSqlAsync($"SELECT set_config('app.tenant_id', {_a.ToString("D")}, true)");
            Assert.Empty(await db.Set<Workspace>().ToListAsync());
            Assert.Empty(await db.Set<WorkspaceMembership>().ToListAsync());
            Assert.Empty(await db.Set<WorkspaceOwnerOffer>().ToListAsync());
        }
        Assert.Empty(await db.Set<Workspace>().ToListAsync());
        await using (var own = await BeginAsync(db, null, nominee))
        {
            var visible = await db.Set<WorkspaceOwnerOffer>().AsNoTracking().SingleAsync();
            Assert.Equal((offerId, "C"), (visible.Id, visible.WorkspaceName));
            Assert.Empty(await db.Set<Workspace>().ToListAsync());
            Assert.Empty(await db.Set<WorkspaceMembership>().ToListAsync());
            Assert.Equal(0, await db.Set<WorkspaceOwnerOffer>().ExecuteDeleteAsync());
            Assert.Equal(0, await db.Set<WorkspaceOwnerOffer>().ExecuteUpdateAsync(setters =>
                setters.SetProperty(o => o.WorkspaceName, "Other")));
        }
        await using (var wrong = await db.Database.BeginTransactionAsync())
        {
            await DirectoryTransaction.BindAcceptanceAsync(db, _c, Guid.NewGuid(), CancellationToken.None);
            Assert.Empty(await db.Set<WorkspaceOwnerOffer>().ToListAsync());
            Assert.Equal(0, await db.Set<WorkspaceOwnerOffer>().ExecuteDeleteAsync());
        }
        await using (var acceptance = await db.Database.BeginTransactionAsync())
        {
            await DirectoryTransaction.BindAcceptanceAsync(db, _c, offerId, CancellationToken.None);
            Assert.Equal(offerId, await db.Set<WorkspaceOwnerOffer>().Select(o => o.Id).SingleAsync());
            var denied = await Assert.ThrowsAsync<PostgresException>(() =>
                db.Set<WorkspaceOwnerOffer>().ExecuteUpdateAsync(setters => setters.SetProperty(o => o.WorkspaceName, "Other")));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }
        await using (var nomination = await db.Database.BeginTransactionAsync())
        {
            await DirectoryTransaction.BindNominationAsync(db, _c, CancellationToken.None);
            Assert.Equal(1, await db.Set<WorkspaceOwnerOffer>().ExecuteDeleteAsync());
            await nomination.RollbackAsync();
        }
        await using (var ordinary = await db.Database.BeginTransactionAsync())
        {
            await DirectoryTransaction.BindWorkspaceAsync(db, _c, CancellationToken.None);
            Assert.Empty(await db.Set<WorkspaceOwnerOffer>().ToListAsync());
        }
        Assert.Equal(1, await db.Users.Where(u => u.Id == nominee).ExecuteDeleteAsync());
        await using var verify = Admin(database);
        Assert.Empty(await verify.Set<WorkspaceOwnerOffer>().ToListAsync());
        Assert.True(await verify.AuditEvents.AnyAsync(e => e.Id == offerId));
    }

    [PostgresFact]
    public async Task GeneratedDirectory_EveryTable_IsOwnedByOwnerRoleAndForced()
    {
        await using var database = await CreateAsync();
        await WorkspaceDirectorySchema.AssertForcedAsync(database);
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

            // Even when a writer skips the guard, an invisible membership still blocks account deletion.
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

            // Seeing an owner flag in an account listing never authorizes a workspace operation.
            Assert.Null(await db.ReadWorkspaceAuthorityAsync(_member, TenantScope.ForTenant(_a)));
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

    [PostgresTheory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AccountGuard_AlreadyScoped_RefusesBeforeRemovingAnyMembership(bool tenant, bool account)
    {
        await using var database = await CreateSeededAsync(memberOwnsA: false);
        var before = await CommittedAsync(database);
        await using var db = Runtime(database.CreateRuntimeDataSource());
        await using var transaction = await BeginAsync(db, tenant ? _a : null, account ? _other : null);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AccountMembershipGuard(db).RemoveForAccountDeletionAsync(_member, OwnerError));
        Assert.Contains("already has a directory scope", error.Message);
        await transaction.CommitAsync();
        Assert.Equal(before, await CommittedAsync(database));
    }

    [PostgresFact]
    public async Task AccountGuard_RequiresSerializableTransaction_AndRollbackClearsScope()
    {
        await using var database = await CreateSeededAsync(memberOwnsA: false);
        var before = await CommittedAsync(database);
        await using var db = Runtime(database.CreateRuntimeDataSource(o => o.NoResetOnClose = true));
        var guard = new AccountMembershipGuard(db);
        await Assert.ThrowsAsync<InvalidOperationException>(() => guard.RemoveForAccountDeletionAsync(_member, OwnerError));
        await using (var weak = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => guard.RemoveForAccountDeletionAsync(_member, OwnerError));
            await weak.RollbackAsync();
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            Assert.True((await guard.RemoveForAccountDeletionAsync(_member, OwnerError)).IsSuccess);
            await transaction.RollbackAsync();
            Assert.Equal(0, await db.Set<Workspace>().CountAsync());
        }

        Assert.Equal(before, await CommittedAsync(database));
    }

    [PostgresFact]
    public async Task StandaloneAuthority_RetryRebindsAndCommitClearsScopeOnReusedConnection()
    {
        await using var database = await CreateSeededAsync(memberOwnsA: true);
        var runtime = database.CreateRuntimeDataSource(o => o.NoResetOnClose = true);
        var retry = new RetryFirstMembershipRead();
        await using var db = RetryingRuntime(runtime, retry);

        var first = await db.ReadWorkspaceAuthorityAsync(_member, TenantScope.ForTenant(_a));
        Assert.NotNull(first);
        Assert.True(first.IsOwner);
        Assert.Equal(2, retry.Reads);
        Assert.Equal(0, await db.Set<Workspace>().CountAsync());

        var second = await db.ReadWorkspaceAuthorityAsync(_member, TenantScope.ForTenant(_b));
        Assert.NotNull(second);
        Assert.False(second.IsOwner);
        Assert.Equal(_b, second.TenantId);
        Assert.Equal(0, await db.Set<Workspace>().CountAsync());
        Assert.Single(retry.Processes);
    }

    private sealed class RetryFirstMembershipRead : DbCommandInterceptor
    {
        public int Reads { get; private set; }
        public HashSet<int> Processes { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Processes.Add(Assert.IsType<NpgsqlConnection>(command.Connection).ProcessID);
            if (command.CommandText.Contains("WorkspaceMemberships", StringComparison.Ordinal) && ++Reads == 1)
            {
                throw new PostgresException("Retry after scope binding", "ERROR", "ERROR", PostgresErrorCodes.SerializationFailure);
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [PostgresFact]
    public async Task StandaloneAuthority_RejectsEvenAMatchingSessionSetting()
    {
        await using var database = await CreateSeededAsync(memberOwnsA: true);
        var runtime = database.CreateRuntimeDataSource(o => o.NoResetOnClose = true);
        await using var db = Runtime(runtime);
        await db.Database.ExecuteSqlAsync($"SELECT set_config({TenantSetting}, {_a.ToString()}, false)");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            db.ReadWorkspaceAuthorityAsync(_member, TenantScope.ForTenant(_a)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            db.ReadWorkspaceAuthorityAsync(_member, TenantScope.ForTenant(_b)));

        await using var transaction = await db.Database.BeginTransactionAsync();
        Assert.Null(await db.ReadWorkspaceAuthorityAsync(_member, TenantScope.ForTenant(_a)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DirectoryTransaction.BindWorkspaceAsync(db, _a, CancellationToken.None));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AccountDeletion_RetryRechecksSuspendedOwnershipAndCommitsOnlyForNonOwner(bool ownsA)
    {
        await using var database = await CreateSeededAsync(memberOwnsA: ownsA, memberSuspendedInA: true);
        var before = await CommittedAsync(database);
        var retry = new RetryFirstMembershipRead();
        await using var db = RetryingRuntime(database.CreateRuntimeDataSource(o => o.NoResetOnClose = true), retry);
        using var users = new ScriptedUserManager(db);
        var target = await db.Users.SingleAsync(u => u.Id == _member);
        var deletion = new AccountDeletion(db, users, new PlatformOperatorGuard(db), TimeProvider.System, NullLogger.Instance);
        var checks = 0;

        var result = await deletion.ExecuteAsync(target, _member, user =>
        {
            Assert.Equal(_member, user.Id);
            checks++;
            return Task.FromResult(Result.Success());
        }, CancellationToken.None);

        Assert.Equal(2, checks);
        Assert.Equal(2, retry.Reads);
        Assert.Equal(0, await db.Set<Workspace>().CountAsync());
        Assert.Single(retry.Processes);
        await using var verify = Admin(database);
        if (ownsA)
        {
            Assert.Equal(ErrorMessages.User.WorkspaceOwnerCannotDelete, result.Error);
            Assert.Equal(before, await CommittedAsync(database));
            Assert.True(await verify.Users.AnyAsync(u => u.Id == _member));
            Assert.Empty(await verify.AuditEvents.ToListAsync());
            return;
        }

        Assert.True(result.IsSuccess);
        Assert.Equal(new[] { _other, _ownerB }.Order(), await verify.Users.Select(u => u.Id).OrderBy(id => id).ToListAsync());
        var receipt = await verify.AuditEvents.SingleAsync();
        Assert.Equal(_member, receipt.UserId);
        Assert.Equal(AuditActions.AccountDeletion, receipt.Action);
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
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        await DirectoryTransaction.BindWorkspaceAsync(db, tenant, CancellationToken.None);

        var authority = await db.ReadWorkspaceAuthorityAsync(_member, TenantScope.ForTenant(tenant));
        Assert.NotNull(authority);
        Assert.Equal(_membershipId, authority.MembershipId);
        Assert.Equal(scopeA, authority.IsOwner);
        Assert.Equal(_roleId, Assert.Single(authority.RoleIds));
        Assert.True(authority.HasPermission(tenant, _member, _membershipId, permission));
        // Only the approved owner in A has both local codes. Neither code applies to another route.
        Assert.Equal(scopeA, authority.HasPermission(tenant, _member, _membershipId, foreignPermission));
        Assert.False(authority.HasPermission(foreign, _member, _membershipId, foreignPermission));
        Assert.Null(await db.ReadWorkspaceAuthorityAsync(_member, TenantScope.ForTenant(foreign)));
        Assert.Equal(tenant, await db.Set<Workspace>().Select(w => w.Id).SingleAsync());
        Assert.Equal(0, await db.Set<WorkspaceRolePermission>().CountAsync(p => p.TenantId == foreign));
    }

    private static Task<PostgresRestrictedRoleDatabase> CreateAsync() => WorkspaceDirectorySchema.CreateDatabaseAsync();

    /// <summary>
    /// A: the member (owner or not) and the other account, both holding the A role. B: the member with the B role,
    /// under the same membership and role ids as in A, and a distinct owner. C: the other account only.
    /// </summary>
    private async Task<PostgresRestrictedRoleDatabase> CreateSeededAsync(bool memberOwnsA, bool memberSuspendedInA = false)
    {
        var database = await CreateAsync();
        try
        {
            await using var db = Admin(database);
            db.AddRange(
                new ApplicationUser { Id = _member, UserName = "member", EmailConfirmed = true, SecurityStamp = "test" },
                new ApplicationUser { Id = _ownerB, UserName = "owner", EmailConfirmed = true, SecurityStamp = "test" },
                new ApplicationUser { Id = _other, UserName = "other", EmailConfirmed = true, SecurityStamp = "test" });
            foreach (var (tenant, permission) in new[] { (_a, AppPermissions.Roles.View), (_b, AppPermissions.Assistant.Use) })
            {
                db.AddRange(
                    new WorkspaceRole { TenantId = tenant, Id = _roleId, Name = "Support", NormalizedName = "SUPPORT", Rank = 10 },
                    new WorkspaceRolePermission { TenantId = tenant, RoleId = _roleId, Permission = permission },
                    new WorkspaceRoleAssignment { TenantId = tenant, MembershipId = _membershipId, RoleId = _roleId });
            }
            var otherInA = Guid.NewGuid();
            db.AddRange(
                new WorkspaceInstallation { DefaultWorkspaceId = _a, Multiple = true },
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
                new WorkspaceMembership { TenantId = _b, Id = Guid.NewGuid(), UserId = _ownerB, IsOwner = true },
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

    private static MyProjectDbContext RetryingRuntime(NpgsqlDataSource runtime, RetryFirstMembershipRead retry) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(runtime, options => options.EnableRetryOnFailure())
            .AddInterceptors(retry).Options);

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
