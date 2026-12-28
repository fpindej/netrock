using System.Collections.Frozen;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy.Roles;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Infrastructure.Tenancy.Roles;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// Owner role administration, run by the restricted runtime login against the forced row security artifact. Every
/// write revalidates the admitted owner under the workspace lock, refuses stale views, keeps names unique per
/// workspace only and commits exactly one receipt with each real change.
/// </summary>
public sealed class WorkspaceRolesPostgresTests
{
    private const string OwnerStamp = "owner-stamp";
    private const string MemberStamp = "member-stamp";
    private const string OperatorStamp = "operator-stamp";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _member = Guid.NewGuid();
    private readonly Guid _operator = Guid.NewGuid();
    private readonly Guid _ownerSession = Guid.NewGuid();
    private readonly Guid _memberSession = Guid.NewGuid();
    private readonly Guid _operatorSession = Guid.NewGuid();
    private readonly Guid _ownerMembership = Guid.NewGuid();
    private readonly Guid _memberMembership = Guid.NewGuid();
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _support = Guid.NewGuid();
    private readonly Guid _held = Guid.NewGuid();
    private readonly Guid _foreign = Guid.NewGuid();

    private static readonly WorkspaceRoleState SupportState = new("Support", [AppPermissions.Roles.View]);

    [PostgresFact]
    public async Task List_Owner_ReturnsOnlyRoutedRolesWithEffectiveGrantsAndHolders()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        var list = await Roles(db).ListAsync(_a, _ownerMembership);

        Assert.Equal(WorkspaceRoleOutcome.Success, list.Outcome);
        Assert.Equal(new[]
        {
            AppPermissions.Assistant.History, AppPermissions.Assistant.PersonalKeys,
            AppPermissions.Assistant.Premium, AppPermissions.Assistant.Restricted,
            AppPermissions.Assistant.Use, AppPermissions.Assistant.WorkspaceKeys,
            AppPermissions.Roles.View, AppPermissions.WorkspaceMembers.Manage
        }, list.GrantablePermissions);
        Assert.Collection(list.Roles,
            held =>
            {
                Assert.Equal((_held, "Held", 10, 1), (held.Id, held.Name, held.Rank, held.HolderCount));
                Assert.Equal([AppPermissions.Assistant.Use], held.Permissions);
            },
            support =>
            {
                // The stored users.view code is not a workspace grant: inert and never listed.
                Assert.Equal((_support, "Support", 0, 0), (support.Id, support.Name, support.Rank, support.HolderCount));
                Assert.Equal([AppPermissions.Roles.View], support.Permissions);
            });
    }

    [PostgresFact]
    public async Task List_NonOwnerOrForeignRouteOrOperator_ReturnsNothing()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        // Admitted as owner, but the stored membership is not one.
        var demoted = await Roles(db, _member, _memberSession, MemberStamp, _memberMembership).ListAsync(_a, _memberMembership);
        Assert.Equal((WorkspaceRoleOutcome.Forbidden, 0, 0), (demoted.Outcome, demoted.Roles.Count, demoted.GrantablePermissions.Count));

        var foreign = await Roles(db, tenantId: _b).ListAsync(_b, _ownerMembership);
        Assert.Equal((WorkspaceRoleOutcome.Missing, 0), (foreign.Outcome, foreign.Roles.Count));

        var membershipId = Guid.NewGuid();
        var operatorList = await Roles(db, _operator, _operatorSession, OperatorStamp, membershipId).ListAsync(_a, membershipId);
        Assert.Equal((WorkspaceRoleOutcome.Missing, 0), (operatorList.Outcome, operatorList.Roles.Count));
    }

    [PostgresFact]
    public async Task Create_Owner_StoresLowestRankExactGrantsAndOneReceipt()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        var created = await Roles(db).CreateAsync(_a, _ownerMembership, "  Café Ops ",
            [AppPermissions.Roles.View, AppPermissions.Assistant.Use]);

        Assert.Equal(WorkspaceRoleOutcome.Success, created.Outcome);
        var id = Assert.IsType<Guid>(created.RoleId);
        await using var admin = Admin(database);
        var role = await admin.Set<WorkspaceRole>().SingleAsync(r => r.Id == id);
        Assert.Equal((_a, "Café Ops", "CAFÉ OPS", 0), (role.TenantId, role.Name, role.NormalizedName, role.Rank));
        Assert.Equal(new[] { AppPermissions.Assistant.Use, AppPermissions.Roles.View }.Order(StringComparer.Ordinal),
            await GrantsAsync(admin, _a, id));
        Assert.Equal(["workspace_role.created"], await ReceiptsAsync(admin, _a));
        Assert.Empty(await ReceiptsAsync(admin, _b));
        Assert.False(await admin.Set<WorkspaceRoleAssignment>().AnyAsync(a => a.RoleId == id));
    }

    [PostgresFact]
    public async Task Create_NameUsedInOtherWorkspaceOnly_Succeeds()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceRoleOutcome.Success, (await Roles(db).CreateAsync(_a, _ownerMembership, "Foreign", [])).Outcome);

        await using var admin = Admin(database);
        Assert.Equal(2, await admin.Set<WorkspaceRole>().CountAsync(r => r.NormalizedName == "FOREIGN"));
    }

    [PostgresTheory]
    [InlineData("support")]
    [InlineData("  SUPPORT\t")]
    [InlineData("ＳＵＰＰＯＲＴ")]
    public async Task Create_NormalizedNameTaken_IsNameTakenWithoutReceipt(string name)
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceRoleOutcome.NameTaken, (await Roles(db).CreateAsync(_a, _ownerMembership, name, [])).Outcome);

        await using var admin = Admin(database);
        Assert.Equal(2, await admin.Set<WorkspaceRole>().CountAsync(r => r.TenantId == _a));
        Assert.Empty(await ReceiptsAsync(admin, _a));
    }

    public static TheoryData<string, string[]> InvalidCreates => new()
    {
        { "", [] },
        { "   ", [] },
        { "Line\nBreak", [] },
        { new string('x', WorkspaceRoleName.MaxLength + 1), [] },
        { "Ops", ["roles.unknown"] },
        { "Ops", [AppPermissions.Roles.View, AppPermissions.Roles.View] },
        { "Ops", [AppPermissions.Users.View] },
        { "Ops", [AppPermissions.Wildcard] },
        { "Ops", [AppPermissions.Roles.Manage] }
    };

    [PostgresTheory]
    [MemberData(nameof(InvalidCreates))]
    public async Task Create_InvalidNameOrGrant_IsInvalidOnlyForTheOwner(string name, string[] permissions)
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceRoleOutcome.Invalid, (await Roles(db).CreateAsync(_a, _ownerMembership, name, permissions)).Outcome);
        var nonOwner = Roles(db, _member, _memberSession, MemberStamp, _memberMembership, isOwner: false);
        Assert.Equal(WorkspaceRoleOutcome.Forbidden, (await nonOwner.CreateAsync(_a, _memberMembership, name, permissions)).Outcome);

        await using var admin = Admin(database);
        Assert.Equal(2, await admin.Set<WorkspaceRole>().CountAsync(r => r.TenantId == _a));
    }

    [PostgresFact]
    public async Task Create_ConcurrentEquivalentNames_ExactlyOneSucceeds()
    {
        await using var database = await SeedAsync();
        await using var first = Runtime(database);
        await using var second = Runtime(database);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{_a}' FOR UPDATE""");

        var creates = new[]
        {
            Roles(first).CreateAsync(_a, _ownerMembership, "Operations", [AppPermissions.Roles.View]),
            Roles(second).CreateAsync(_a, _ownerMembership, " operations ", [])
        };
        await WaitForWaitersAsync(database, 2);
        await blocker.CommitAsync();
        var outcomes = await Task.WhenAll(creates).WaitAsync(Timeout);

        Assert.Equal(new[] { WorkspaceRoleOutcome.Success, WorkspaceRoleOutcome.NameTaken }.Order(),
            outcomes.Select(o => o.Outcome).Order());
        await using var admin = Admin(database);
        Assert.Equal(1, await admin.Set<WorkspaceRole>().CountAsync(r => r.TenantId == _a && r.NormalizedName == "OPERATIONS"));
        Assert.Equal(["workspace_role.created"], await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task Create_AuditRejected_RollsBackTheRole()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await admin.Database.ExecuteSqlRawAsync(
            """ALTER TABLE audit."WorkspaceAuditEvents" ADD CHECK ("Action" <> 'workspace_role.created')""");
        await using var db = Runtime(database);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            Roles(db).CreateAsync(_a, _ownerMembership, "Ops", [AppPermissions.Roles.View]));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.False(await admin.Set<WorkspaceRole>().AnyAsync(r => r.Name == "Ops"));
        Assert.Equal(1, await admin.Set<WorkspaceRolePermission>().CountAsync(p => p.TenantId == _a && p.RoleId == _support
            && p.Permission == AppPermissions.Roles.View));
    }

    [PostgresFact]
    public async Task Edits_ConcurrentFromSameView_SecondIsStale()
    {
        await using var database = await SeedAsync();
        await using var first = Runtime(database);
        await using var second = Runtime(database);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{_a}' FOR UPDATE""");

        var edits = new[]
        {
            Roles(first).RenameAsync(_a, _ownerMembership, _support, SupportState, "Helpdesk"),
            Roles(second).SetPermissionsAsync(_a, _ownerMembership, _support, SupportState, [AppPermissions.Assistant.Use])
        };
        await WaitForWaitersAsync(database, 2);
        await blocker.CommitAsync();
        var outcomes = await Task.WhenAll(edits).WaitAsync(Timeout);

        Assert.Equal(new[] { WorkspaceRoleOutcome.Success, WorkspaceRoleOutcome.Stale }.Order(), outcomes.Order());
        await using var admin = Admin(database);
        var role = await admin.Set<WorkspaceRole>().SingleAsync(r => r.Id == _support);
        var grants = await GrantsAsync(admin, _a, _support);
        var receipts = await ReceiptsAsync(admin, _a);
        if (outcomes[0] == WorkspaceRoleOutcome.Success)
        {
            Assert.Equal("Helpdesk", role.Name);
            Assert.Equal(["workspace_role.renamed"], receipts);
            Assert.Contains(AppPermissions.Roles.View, grants);
        }
        else
        {
            Assert.Equal("Support", role.Name);
            Assert.Equal(["workspace_role.permissions_changed"], receipts);
            Assert.Equal([AppPermissions.Assistant.Use], grants);
        }
    }

    [PostgresFact]
    public async Task Operations_DeniedOrRejected_LeaveNoScopeOnThePooledConnection()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database, reuseScope: true);

        Assert.Equal(WorkspaceRoleOutcome.Success, (await Roles(db).ListAsync(_a, _ownerMembership)).Outcome);
        Assert.Equal(0, await db.Set<WorkspaceRole>().CountAsync());
        var member = Roles(db, _member, _memberSession, MemberStamp, _memberMembership);
        Assert.Equal(WorkspaceRoleOutcome.Forbidden, (await member.ListAsync(_a, _memberMembership)).Outcome);
        Assert.Equal(0, await db.Set<WorkspaceRole>().CountAsync());
        Assert.Equal(WorkspaceRoleOutcome.NameTaken,
            (await Roles(db).CreateAsync(_a, _ownerMembership, "Held", [])).Outcome);
        Assert.Equal(0, await db.Set<WorkspaceRole>().CountAsync());
        Assert.Equal(WorkspaceRoleOutcome.Success,
            await Roles(db).RenameAsync(_a, _ownerMembership, _support, SupportState, "Helpdesk"));
        Assert.Equal(0, await db.Set<WorkspaceRole>().CountAsync());
    }

    [PostgresFact]
    public async Task Rename_MatchingState_RenamesKeepsRankAndGrantsAndIsIdempotent()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var roles = Roles(db);

        Assert.Equal(WorkspaceRoleOutcome.Success, await roles.RenameAsync(_a, _ownerMembership, _support, SupportState, " Helpdesk "));
        // The same request after a lost response finds its own result and records nothing new.
        Assert.Equal(WorkspaceRoleOutcome.Success, await roles.RenameAsync(_a, _ownerMembership, _support, SupportState, "Helpdesk"));

        await using var admin = Admin(database);
        var role = await admin.Set<WorkspaceRole>().SingleAsync(r => r.Id == _support);
        Assert.Equal(("Helpdesk", "HELPDESK", 0), (role.Name, role.NormalizedName, role.Rank));
        Assert.Equal(new[] { AppPermissions.Roles.View, AppPermissions.Users.View }.Order(StringComparer.Ordinal),
            await GrantsAsync(admin, _a, _support));
        Assert.Equal(["workspace_role.renamed"], await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task Rename_StaleOrTakenOrForeign_ChangesNothing()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var roles = Roles(db);

        Assert.Equal(WorkspaceRoleOutcome.Stale,
            await roles.RenameAsync(_a, _ownerMembership, _support, SupportState with { Name = "Old" }, "New"));
        Assert.Equal(WorkspaceRoleOutcome.Stale,
            await roles.RenameAsync(_a, _ownerMembership, _support, SupportState with { Permissions = [] }, "New"));
        Assert.Equal(WorkspaceRoleOutcome.NameTaken,
            await roles.RenameAsync(_a, _ownerMembership, _support, SupportState, "held"));
        Assert.Equal(WorkspaceRoleOutcome.NotFound,
            await roles.RenameAsync(_a, _ownerMembership, _foreign, new WorkspaceRoleState("Foreign", []), "Stolen"));

        // A case-only change of the role's own name is not a collision with itself.
        Assert.Equal(WorkspaceRoleOutcome.Success,
            await roles.RenameAsync(_a, _ownerMembership, _support, SupportState, "SUPPORT"));

        await using var admin = Admin(database);
        Assert.Equal("Foreign", (await admin.Set<WorkspaceRole>().SingleAsync(r => r.Id == _foreign)).Name);
        Assert.Empty(await ReceiptsAsync(admin, _b));
        Assert.Equal(["workspace_role.renamed"], await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task SetPermissions_MatchingState_ReplacesEveryStoredGrantOnce()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var roles = Roles(db);

        Assert.Equal(WorkspaceRoleOutcome.Success,
            await roles.SetPermissionsAsync(_a, _ownerMembership, _support, SupportState, [AppPermissions.Assistant.Use]));
        Assert.Equal(WorkspaceRoleOutcome.Success,
            await roles.SetPermissionsAsync(_a, _ownerMembership, _support, SupportState, [AppPermissions.Assistant.Use]));

        await using var admin = Admin(database);
        // The inert users.view code is gone with the old grant. Rank and name stay.
        Assert.Equal([AppPermissions.Assistant.Use], await GrantsAsync(admin, _a, _support));
        var role = await admin.Set<WorkspaceRole>().SingleAsync(r => r.Id == _support);
        Assert.Equal(("Support", 0), (role.Name, role.Rank));
        Assert.Equal(["workspace_role.permissions_changed"], await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task SetPermissions_RestrictiveDeletePolicy_RollsBackRatherThanRetainingAccess()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        var original = await GrantsAsync(admin, _a, _support);
        await admin.Database.ExecuteSqlRawAsync("""
            CREATE POLICY prevent_revocation ON auth."WorkspaceRolePermissions"
            AS RESTRICTIVE FOR DELETE USING ("Permission" <> 'roles.view')
            """);
        await using var db = Runtime(database);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Roles(db).SetPermissionsAsync(_a, _ownerMembership, _support, SupportState, [AppPermissions.Assistant.Use]));
        Assert.Equal(original, await GrantsAsync(admin, _a, _support));
        Assert.Empty(await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task SetPermissions_StaleInvalidOrForeign_ChangesNothing()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var roles = Roles(db);

        Assert.Equal(WorkspaceRoleOutcome.Stale, await roles.SetPermissionsAsync(_a, _ownerMembership, _support,
            SupportState with { Permissions = [AppPermissions.Assistant.Use] }, []));
        Assert.Equal(WorkspaceRoleOutcome.Invalid, await roles.SetPermissionsAsync(_a, _ownerMembership, _support,
            SupportState, [AppPermissions.Users.View]));
        Assert.Equal(WorkspaceRoleOutcome.NotFound, await roles.SetPermissionsAsync(_a, _ownerMembership, _foreign,
            new WorkspaceRoleState("Foreign", []), [AppPermissions.Roles.View]));

        await using var admin = Admin(database);
        Assert.Equal(new[] { AppPermissions.Roles.View, AppPermissions.Users.View }.Order(StringComparer.Ordinal),
            await GrantsAsync(admin, _a, _support));
        Assert.Empty(await GrantsAsync(admin, _b, _foreign));
        Assert.Empty(await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task Delete_UnassignedMatchingRole_RemovesRoleAndGrantsWithReceipt()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceRoleOutcome.Success, await Roles(db).DeleteAsync(_a, _ownerMembership, _support, SupportState));
        Assert.Equal(WorkspaceRoleOutcome.NotFound, await Roles(db).DeleteAsync(_a, _ownerMembership, _support, SupportState));

        await using var admin = Admin(database);
        Assert.False(await admin.Set<WorkspaceRole>().AnyAsync(r => r.Id == _support));
        Assert.Empty(await GrantsAsync(admin, _a, _support));
        Assert.Equal(["workspace_role.deleted"], await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task Delete_InvisibleAssignment_StillBlocksDeleteAndReceipt()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await admin.Database.ExecuteSqlRawAsync("""
            CREATE POLICY hide_holders ON auth."WorkspaceRoleAssignments" AS RESTRICTIVE FOR SELECT USING (false)
            """);
        await using var db = Runtime(database);
        Assert.Equal(WorkspaceRoleOutcome.Assigned, await Roles(db).DeleteAsync(_a, _ownerMembership, _held,
            new WorkspaceRoleState("Held", [AppPermissions.Assistant.Use])));
        Assert.True(await admin.Set<WorkspaceRoleAssignment>().AnyAsync(a => a.TenantId == _a && a.RoleId == _held));
        Assert.Equal([AppPermissions.Assistant.Use], await GrantsAsync(admin, _a, _held));
        Assert.Empty(await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task Delete_BlockedByPolicy_DoesNotClaimTheRoleHasMembers()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await admin.Database.ExecuteSqlRawAsync("""
            CREATE POLICY block_removal ON auth."WorkspaceRoles" AS RESTRICTIVE FOR DELETE USING (false)
            """);
        await using var db = Runtime(database);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Roles(db).DeleteAsync(_a, _ownerMembership, _support, SupportState));
        Assert.Empty(await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task Delete_AssignedStaleOrForeign_KeepsRoleAndAssignments()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var roles = Roles(db);

        Assert.Equal(WorkspaceRoleOutcome.Assigned, await roles.DeleteAsync(_a, _ownerMembership, _held,
            new WorkspaceRoleState("Held", [AppPermissions.Assistant.Use])));
        Assert.Equal(WorkspaceRoleOutcome.Stale, await roles.DeleteAsync(_a, _ownerMembership, _support,
            SupportState with { Name = "Renamed" }));
        Assert.Equal(WorkspaceRoleOutcome.NotFound, await roles.DeleteAsync(_a, _ownerMembership, _foreign,
            new WorkspaceRoleState("Foreign", [])));

        await using var admin = Admin(database);
        Assert.Equal(3, await admin.Set<WorkspaceRole>().CountAsync());
        Assert.True(await admin.Set<WorkspaceRoleAssignment>().AnyAsync(a => a.TenantId == _a && a.RoleId == _held));
        Assert.Equal([AppPermissions.Assistant.Use], await GrantsAsync(admin, _a, _held));
        Assert.Empty(await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task Writes_NonOwnerMemberOrPlatformOperator_AreDeniedWithoutWriting()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        // Admitted as an owner, then found to be a plain member under the lock.
        var member = Roles(db, _member, _memberSession, MemberStamp, _memberMembership);
        Assert.Equal(WorkspaceRoleOutcome.Forbidden, (await member.CreateAsync(_a, _memberMembership, "Ops", [])).Outcome);
        Assert.Equal(WorkspaceRoleOutcome.Forbidden, await member.RenameAsync(_a, _memberMembership, _support, SupportState, "Ops"));
        Assert.Equal(WorkspaceRoleOutcome.Forbidden, await member.DeleteAsync(_a, _memberMembership, _support, SupportState));

        // A platform operator has no membership, so its global role grants nothing here.
        var membershipId = Guid.NewGuid();
        var platform = Roles(db, _operator, _operatorSession, OperatorStamp, membershipId);
        Assert.Equal(WorkspaceRoleOutcome.Missing, (await platform.CreateAsync(_a, membershipId, "Ops", [])).Outcome);
        Assert.Equal(WorkspaceRoleOutcome.Missing,
            await platform.SetPermissionsAsync(_a, membershipId, _support, SupportState, []));
        Assert.Equal(WorkspaceRoleOutcome.Missing, await platform.DeleteAsync(_a, membershipId, _support, SupportState));

        // The admitted membership must be the one the form was opened with.
        Assert.Equal(WorkspaceRoleOutcome.Forbidden,
            (await Roles(db).CreateAsync(_a, Guid.NewGuid(), "Ops", [])).Outcome);
        // A route for another workspace never reaches its roles.
        Assert.Equal(WorkspaceRoleOutcome.Missing,
            await Roles(db, tenantId: _b).DeleteAsync(_b, _ownerMembership, _foreign, new WorkspaceRoleState("Foreign", [])));

        await using var admin = Admin(database);
        Assert.Equal(3, await admin.Set<WorkspaceRole>().CountAsync());
        Assert.False(await admin.Set<WorkspaceAuditEvent>().AnyAsync());
    }

    [PostgresFact]
    public async Task Write_LastOwnerDemotedWhileWaiting_IsMissing()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""
            UPDATE auth."WorkspaceMemberships" SET "Owner" = false
            WHERE "TenantId" = '{_a}' AND "Id" = '{_ownerMembership}'
            """);

        var delete = Roles(db).DeleteAsync(_a, _ownerMembership, _support, SupportState);
        await WaitForWaitersAsync(database, 1);
        await blocker.CommitAsync();

        // Demoting the only owner freezes the workspace, so the decision after the wait finds no authority at all.
        Assert.Equal(WorkspaceRoleOutcome.Missing, await delete.WaitAsync(Timeout));
        await using var admin = Admin(database);
        Assert.True(await admin.Set<WorkspaceRole>().AnyAsync(r => r.Id == _support));
    }

    [PostgresFact]
    public async Task Position_TwoOwnersUsingOneCatalog_OnlyOneMoveCommits()
    {
        await using var database = await SeedAsync();
        await using var first = Runtime(database);
        await using var second = Runtime(database);
        var revision = (await Roles(first).ListAsync(_a, _ownerMembership)).Revision;
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{_a}' FOR UPDATE""");
        var moves = new[]
        {
            Roles(first).PositionAsync(_a, _ownerMembership, _support, revision, _held, RolePlacement.Above),
            Roles(second).PositionAsync(_a, _ownerMembership, _held, revision, null, RolePlacement.NoAuthority)
        };
        await WaitForWaitersAsync(database, 2);
        await blocker.CommitAsync();
        var outcomes = await Task.WhenAll(moves).WaitAsync(Timeout);
        Assert.Equal(new[] { WorkspaceRoleOutcome.Success, WorkspaceRoleOutcome.Stale }.Order(), outcomes.Order());
        await using var admin = Admin(database);
        Assert.Equal(["workspace_role.repositioned"], await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task Position_OnlyRole_CanLeaveBaseUnlessHolderIsUnverified()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        await using var admin = Admin(database);
        var service = Roles(db);
        Assert.Equal(WorkspaceRoleOutcome.Success, await service.DeleteAsync(_a, _ownerMembership, _support, SupportState));
        var revision = (await service.ListAsync(_a, _ownerMembership)).Revision;
        Assert.Equal(WorkspaceRoleOutcome.Success, await service.PositionAsync(_a, _ownerMembership, _held, revision, null, RolePlacement.NoAuthority));
        var places = await service.PlacementsAsync(_a, _ownerMembership, _held);
        Assert.Contains(places.Options, o => o.CanPlace && o.Placement == RolePlacement.Above && o.AnchorRoleId is null);
        await admin.Users.Where(u => u.Id == _member).ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailConfirmed, false));
        var blocked = await service.PlacementsAsync(_a, _ownerMembership, _held);
        Assert.Contains(blocked.Options, o => !o.CanPlace && o.LockReason == RolePlacementLockReason.HoldersNotVerified);
        Assert.Equal(WorkspaceRoleOutcome.HoldersNotVerified,
            await service.PositionAsync(_a, _ownerMembership, _held, places.Revision, null, RolePlacement.Above));
        Assert.Equal(0, await admin.Set<WorkspaceRole>().Where(r => r.Id == _held).Select(r => r.Rank).SingleAsync());
    }

    private WorkspaceRoleService Roles(MyProjectDbContext db, Guid? userId = null, Guid? sessionId = null,
        string stamp = OwnerStamp, Guid? membershipId = null, bool isOwner = true, Guid? tenantId = null)
    {
        var account = userId ?? _owner;
        var http = new DefaultHttpContext();
        http.Features.Set(new ValidatedSession(account, sessionId ?? _ownerSession, HashHelper.Sha256(stamp)));
        var admission = new WorkspaceAdmission();
        admission.Bind(new WorkspaceAuthority(tenantId ?? _a, "A", account, membershipId ?? _ownerMembership, isOwner,
            0, FrozenSet<Guid>.Empty, FrozenSet<string>.Empty));
        return new WorkspaceRoleService(db, _clock, admission, new HttpContextAccessor { HttpContext = http });
    }

    /// <summary>
    /// A: the owner, a plain member holding Held, Support (with an inert users.view code) and Held. B: owned by the
    /// member, with its own role named Foreign. The operator holds the global platform role and no membership.
    /// </summary>
    private async Task<PostgresRestrictedRoleDatabase> SeedAsync()
    {
        var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        try
        {
            await using var db = Admin(database);
            var now = _clock.GetUtcNow().UtcDateTime;
            var platformRole = Guid.NewGuid();
            db.Roles.Add(new ApplicationRole
            {
                Id = platformRole,
                Name = AppRoles.Superuser,
                NormalizedName = AppRoles.Superuser.ToUpperInvariant(),
                IsSystem = true,
                Rank = 300,
                Scope = RoleScope.Platform,
                GrantsAllPermissions = true
            });
            db.AddRange(
                new ApplicationUser { Id = _owner, UserName = "owner", EmailConfirmed = true, SecurityStamp = OwnerStamp },
                new ApplicationUser { Id = _member, UserName = "member", EmailConfirmed = true, SecurityStamp = MemberStamp },
                new ApplicationUser { Id = _operator, UserName = "operator", EmailConfirmed = true, SecurityStamp = OperatorStamp },
                Session(_ownerSession, _owner, now),
                Session(_memberSession, _member, now),
                Session(_operatorSession, _operator, now),
                new IdentityUserRole<Guid> { UserId = _operator, RoleId = platformRole },
                new WorkspaceInstallation { DefaultWorkspaceId = _a, Multiple = true },
                new Workspace { Id = _a, Name = "A", Status = WorkspaceStatus.Active },
                new Workspace { Id = _b, Name = "B", Status = WorkspaceStatus.Active },
                new WorkspaceMembership { TenantId = _a, Id = _ownerMembership, UserId = _owner, IsOwner = true },
                new WorkspaceMembership { TenantId = _a, Id = _memberMembership, UserId = _member },
                new WorkspaceMembership { TenantId = _b, Id = Guid.NewGuid(), UserId = _member, IsOwner = true },
                new WorkspaceRole { TenantId = _a, Id = _support, Name = "Support", NormalizedName = "SUPPORT", Rank = 0 },
                new WorkspaceRole { TenantId = _a, Id = _held, Name = "Held", NormalizedName = "HELD", Rank = 10 },
                new WorkspaceRole { TenantId = _b, Id = _foreign, Name = "Foreign", NormalizedName = "FOREIGN", Rank = 0 },
                new WorkspaceRolePermission { TenantId = _a, RoleId = _support, Permission = AppPermissions.Roles.View },
                new WorkspaceRolePermission { TenantId = _a, RoleId = _support, Permission = AppPermissions.Users.View },
                new WorkspaceRolePermission { TenantId = _a, RoleId = _held, Permission = AppPermissions.Assistant.Use },
                new WorkspaceRoleAssignment { TenantId = _a, MembershipId = _memberMembership, RoleId = _held });
            await db.SaveChangesAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private static UserSession Session(Guid id, Guid userId, DateTime now) => new()
    {
        Id = id,
        UserId = userId,
        CreatedAt = now,
        ExpiresAt = now.AddDays(7),
        IsPersistent = false
    };

    // The superuser connection bypasses row security, for seeding and for reading committed state.
    private static MyProjectDbContext Admin(PostgresRestrictedRoleDatabase database) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(database.AdminConnectionString).Options);

    // One pooled runtime connection. With reuseScope, a scope left on it would survive into the next statement.
    private static MyProjectDbContext Runtime(PostgresRestrictedRoleDatabase database, bool reuseScope = false) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(database.CreateRuntimeDataSource(o => o.NoResetOnClose = reuseScope),
                npgsql => npgsql.EnableRetryOnFailure())
            .Options);

    private static async Task<string[]> GrantsAsync(MyProjectDbContext admin, Guid tenantId, Guid roleId) =>
        (await admin.Set<WorkspaceRolePermission>()
            .Where(p => p.TenantId == tenantId && p.RoleId == roleId)
            .Select(p => p.Permission)
            .ToListAsync())
        .Order(StringComparer.Ordinal)
        .ToArray();

    private static async Task<string[]> ReceiptsAsync(MyProjectDbContext admin, Guid tenantId) =>
        (await admin.Set<WorkspaceAuditEvent>().Where(e => e.TenantId == tenantId).Select(e => e.Action).ToListAsync())
        .Order(StringComparer.Ordinal)
        .ToArray();

    /// <summary>Waits until the runtime login has <paramref name="count"/> statements waiting on locks.</summary>
    private static async Task WaitForWaitersAsync(PostgresRestrictedRoleDatabase database, int count)
    {
        await using var probe = new NpgsqlConnection(database.AdminConnectionString);
        await probe.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FROM pg_stat_activity
            WHERE datname = current_database() AND usename = @runtime AND wait_event_type = 'Lock'
            """, probe);
        command.Parameters.AddWithValue("runtime", database.RuntimeRole);
        for (var attempt = 0; attempt < 400; attempt++)
        {
            if ((long)(await command.ExecuteScalarAsync() ?? 0L) >= count)
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Fail($"Expected {count} runtime statements waiting on a lock.");
    }

    /// <summary>One superuser transaction outside EF, held open until it commits or is disposed.</summary>
    private sealed class Blocker : IAsyncDisposable
    {
        private readonly NpgsqlConnection _connection;
        private readonly NpgsqlTransaction _transaction;

        private Blocker(NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            _connection = connection;
            _transaction = transaction;
        }

        public static async Task<Blocker> BeginAsync(PostgresRestrictedRoleDatabase database)
        {
            var connection = new NpgsqlConnection(
                new NpgsqlConnectionStringBuilder(database.AdminConnectionString) { Pooling = false }.ConnectionString);
            try
            {
                await connection.OpenAsync();
                return new Blocker(connection, await connection.BeginTransactionAsync());
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, _connection, _transaction);
            await command.ExecuteNonQueryAsync();
        }

        public Task CommitAsync() => _transaction.CommitAsync();

        public async ValueTask DisposeAsync()
        {
            await _transaction.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
