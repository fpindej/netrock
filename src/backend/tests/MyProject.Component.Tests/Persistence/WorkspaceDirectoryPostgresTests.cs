using Microsoft.EntityFrameworkCore;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Tenancy.Directory;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>Exercises the directory schema using independent connections and real PostgreSQL constraints.</summary>
public sealed class WorkspaceDirectoryPostgresTests
{
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _account = Guid.NewGuid();
    private readonly Guid _memberA = Guid.NewGuid();
    private readonly Guid _memberB = Guid.NewGuid();
    private readonly Guid _roleA = Guid.NewGuid();
    private readonly Guid _roleB = Guid.NewGuid();

    [PostgresFact]
    public async Task Demotion_MustClearPreviousOwnershipApproval()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await SeedAsync(database);
        await using var db = database.CreateContext();
        var owner = db.Set<WorkspaceMembership>().Where(m => m.TenantId == _a && m.Id == _memberA);
        Assert.Equal(1, await owner.ExecuteUpdateAsync(s => s.SetProperty(m => m.IsOwner, true)
            .SetProperty(m => m.OwnerApprovedAfterLockId, Guid.NewGuid())));
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            owner.ExecuteUpdateAsync(s => s.SetProperty(m => m.IsOwner, false)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal("CK_WorkspaceMembership_Approval", error.ConstraintName);
        Assert.Equal(1, await owner.ExecuteUpdateAsync(s => s.SetProperty(m => m.IsOwner, false)
            .SetProperty(m => m.OwnerApprovedAfterLockId, (Guid?)null)));
    }

    [PostgresFact]
    public async Task Assignments_RequireBothMembershipAndRoleInTargetWorkspace()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await SeedAsync(database);

        await RejectAsync(database, Assignment(_a, _memberA, _roleB), PostgresErrorCodes.ForeignKeyViolation);
        await RejectAsync(database, Assignment(_a, _memberB, _roleA), PostgresErrorCodes.ForeignKeyViolation);
        await RejectAsync(database, Assignment(_b, _memberA, _roleB), PostgresErrorCodes.ForeignKeyViolation);
        await RejectAsync(database, Assignment(_b, _memberB, _roleA), PostgresErrorCodes.ForeignKeyViolation);
        await RejectAsync(database, new WorkspaceRolePermission
        {
            TenantId = _a,
            RoleId = _roleB,
            Permission = "users.view"
        }, PostgresErrorCodes.ForeignKeyViolation);

        await using var read = database.CreateContext();
        Assert.Equal(2, await read.Set<WorkspaceRoleAssignment>().CountAsync());
        Assert.Empty(await read.Set<WorkspaceRolePermission>().ToListAsync());
        Assert.Empty(await read.UserRoles.ToListAsync());
    }

    [PostgresFact]
    public async Task Directory_RejectsInvalidRows_AndScopesNamesLocally()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await SeedAsync(database);
        await RejectAsync(database, new Workspace { Id = Guid.Empty, Name = "Invalid" }, PostgresErrorCodes.CheckViolation);
        await RejectAsync(database, Role(_a, Guid.NewGuid()), PostgresErrorCodes.UniqueViolation);
        await RejectAsync(database, new Workspace { Id = Guid.NewGuid(), Name = "  " }, PostgresErrorCodes.CheckViolation);
        var invalidRole = Role(_a, Guid.NewGuid());
        invalidRole.NormalizedName = "OTHER";
        invalidRole.Rank = -1;
        await RejectAsync(database, invalidRole, PostgresErrorCodes.CheckViolation);
        foreach (var permission in new[] { "", "*", "users.*", "users.view ", "users.view\n", "Users.View" })
        {
            await RejectAsync(database, new WorkspaceRolePermission
            {
                TenantId = _a,
                RoleId = _roleA,
                Permission = permission
            }, PostgresErrorCodes.CheckViolation);
        }

        await using var read = database.CreateContext();
        Assert.Equal(2, await read.Set<WorkspaceRole>().CountAsync(r => r.NormalizedName == "SUPPORT"));
        Assert.All(await read.Set<Workspace>().ToListAsync(), w => Assert.Equal(WorkspaceStatus.Pending, w.Status));
    }

    [PostgresFact]
    public async Task Membership_CompetingCreates_OnlyOneWinsForTheSameAccountAndWorkspace()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using (var seed = database.CreateContext())
        {
            seed.Add(new Workspace { Id = _a, Name = "First" });
            seed.Add(Account());
            await seed.SaveChangesAsync();
        }

        var results = await Task.WhenAll(TryInsertAsync(_memberA), TryInsertAsync(_memberB));
        Assert.Single(results, success => success);
        await using var read = database.CreateContext();
        Assert.Single(await read.Set<WorkspaceMembership>().ToListAsync());

        async Task<bool> TryInsertAsync(Guid id)
        {
            await using var context = database.CreateContext();
            context.Add(Member(_a, id));
            try
            {
                await context.SaveChangesAsync();
                return true;
            }
            catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                return false;
            }
        }
    }

    [PostgresFact]
    public async Task RemovingRole_RequiresUnassignmentAndCascadesOnlyItsOwnPermissions_EvenWithMatchingIds()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await SeedAsync(database);
        await using (var context = database.CreateContext())
        {
            var sameId = Role(_b, _roleA);
            sameId.Name = "Operations";
            sameId.NormalizedName = "OPERATIONS";
            context.AddRange(sameId, Assignment(_b, _memberB, _roleA));
            foreach (var tenant in new[] { _a, _b })
            {
                context.Add(new WorkspaceRolePermission { TenantId = tenant, RoleId = _roleA, Permission = "users.view" });
            }
            await context.SaveChangesAsync();
        }

        await using (var context = database.CreateContext())
        {
            context.Remove(await context.Set<WorkspaceRole>().SingleAsync(r => r.TenantId == _a && r.Id == _roleA));
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Equal(WorkspaceRoleAssignment.RoleConstraint, Assert.IsType<PostgresException>(error.InnerException).ConstraintName);
            await context.Set<WorkspaceRoleAssignment>().Where(a => a.TenantId == _a && a.RoleId == _roleA).ExecuteDeleteAsync();
            await context.SaveChangesAsync();
        }

        await using var read = database.CreateContext();
        var remaining = Assert.Single(await read.Set<WorkspaceRolePermission>().ToListAsync());
        Assert.Equal(_b, remaining.TenantId);
        Assert.Equal(_roleA, remaining.RoleId);
        var assignments = await read.Set<WorkspaceRoleAssignment>().ToListAsync();
        Assert.Equal(2, assignments.Count);
        Assert.All(assignments, assignment => Assert.Equal(_b, assignment.TenantId));
    }

    [PostgresFact]
    public async Task RemovingMembership_ClearsOnlyItsGrants_AndPreventsImplicitAccountDeletion()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await SeedAsync(database);
        await using (var context = database.CreateContext())
        {
            context.Users.Remove(await context.Users.SingleAsync());
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Equal(PostgresErrorCodes.RestrictViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        }

        await using (var context = database.CreateContext())
        {
            var member = await context.Set<WorkspaceMembership>().SingleAsync(m => m.TenantId == _a);
            context.Remove(member);
            await context.SaveChangesAsync();
            context.Add(Member(_a, Guid.NewGuid()));
            await context.SaveChangesAsync();
        }

        await using var read = database.CreateContext();
        var remaining = Assert.Single(await read.Set<WorkspaceRoleAssignment>().ToListAsync());
        Assert.Equal(_b, remaining.TenantId);
        Assert.Equal(_memberB, remaining.MembershipId);
        Assert.Equal(2, await read.Set<WorkspaceMembership>().CountAsync());
        Assert.Equal(_account, (await read.Users.SingleAsync()).Id);
    }

    private async Task SeedAsync(IdentityPostgresDatabase database)
    {
        await using var context = database.CreateContext();
        context.AddRange(Account(),
            new Workspace { Id = _a, Name = "First" }, new Workspace { Id = _b, Name = "Second" },
            Member(_a, _memberA), Member(_b, _memberB),
            Role(_a, _roleA), Role(_b, _roleB),
            Assignment(_a, _memberA, _roleA), Assignment(_b, _memberB, _roleB));
        await context.SaveChangesAsync();
    }

    private ApplicationUser Account() => new() { Id = _account, UserName = "member", SecurityStamp = "test" };

    private WorkspaceMembership Member(Guid tenant, Guid id) =>
        new() { TenantId = tenant, Id = id, UserId = _account };

    private static WorkspaceRole Role(Guid tenant, Guid id) =>
        new() { TenantId = tenant, Id = id, Name = "Support", NormalizedName = "SUPPORT", Rank = 10 };

    private static WorkspaceRoleAssignment Assignment(Guid tenant, Guid member, Guid role) =>
        new() { TenantId = tenant, MembershipId = member, RoleId = role };

    private static async Task RejectAsync(IdentityPostgresDatabase database, object row, string expectedState)
    {
        await using var context = database.CreateContext();
        context.Add(row);
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Equal(expectedState, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }
}
