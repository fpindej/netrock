using System.Collections.Frozen;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Application.Tenancy.Members;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Infrastructure.Tenancy.Members;
using MyProject.Infrastructure.Tenancy.Roles;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// Owner member administration, run by the restricted runtime login against the forced row security artifacts.
/// Every write revalidates the admitted owner under the workspace lock, locks and rereads the target, refuses owners,
/// the caller's own membership and stale views, assigns only the routed workspace's roles, grants new roles only to a
/// verified account and commits exactly one receipt, targeting the membership, with each real change.
/// </summary>
public sealed class WorkspaceMembersPostgresTests
{
    private const string OwnerStamp = "owner-stamp";
    private const string MemberStamp = "member-stamp";
    private const string OperatorStamp = "operator-stamp";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _member = Guid.NewGuid();
    private readonly Guid _idle = Guid.NewGuid();
    private readonly Guid _revoked = Guid.NewGuid();
    private readonly Guid _operator = Guid.NewGuid();
    private readonly Guid _ownerSession = Guid.NewGuid();
    private readonly Guid _memberSession = Guid.NewGuid();
    private readonly Guid _operatorSession = Guid.NewGuid();
    private readonly Guid _ownerMembership = new("00000000-0000-0000-0000-000000000003");
    private readonly Guid _memberMembership = new("00000000-0000-0000-0000-000000000002");
    private readonly Guid _idleMembership = new("00000000-0000-0000-0000-000000000001");
    private readonly Guid _revokedMembership = new("00000000-0000-0000-0000-000000000004");
    private readonly Guid _foreignMembership = Guid.NewGuid();
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _support = Guid.NewGuid();
    private readonly Guid _held = Guid.NewGuid();
    private readonly Guid _foreignSupport = Guid.NewGuid();

    private WorkspaceMemberState MemberState => new([_held], false);

    private static readonly WorkspaceMemberState IdleState = new([], true);

    [PostgresFact]
    public async Task List_Owner_ReturnsRoutedMembersWithLocalRolesFlagsAndMaskedAddressesOnly()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        var list = await Members(db).ListAsync(_a, _ownerMembership, 1, 10);

        Assert.Equal((WorkspaceMemberOutcome.Success, 4, 1, 10), (list.Outcome, list.TotalCount, list.PageNumber, list.PageSize));
        // Owners first, then by local ID, independent of email. The member's workspace B membership and roles never appear.
        Assert.Equal(
            [
                (_ownerMembership, "o***@e***.test", true, false, "", false),
                (_revokedMembership, "r***@e***.test", true, false, "", false),
                (_idleMembership, "i***@e***.test", false, true, "", true),
                (_memberMembership, "m***@e***.test", false, false, _held.ToString(), true)
            ],
            list.Members.Select(m => (m.MembershipId, m.Email, m.IsOwner, m.IsSuspended, string.Join(",", m.RoleIds), m.CanManage))
                .ToArray());
    }

    [PostgresFact]
    public async Task List_UnverifiedAddress_IsWithheldEvenFromTheOwner()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await admin.Users.Where(u => u.Id == _member).ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailConfirmed, false));
        await using var db = Runtime(database);
        var list = await Members(db).ListAsync(_a, _ownerMembership, 1, 10);
        Assert.Null(Assert.Single(list.Members, m => m.MembershipId == _memberMembership).Email);
    }

    [PostgresFact]
    public async Task List_RevocationAfterAdmission_ReturnsNoPersonalDataOrCounts()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var members = Members(db);
        await using var admin = Admin(database);
        await admin.Set<UserSession>().Where(s => s.Id == _ownerSession)
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.RevokedAt, _clock.GetUtcNow().UtcDateTime));
        var page = await members.ListAsync(_a, _ownerMembership, 1, 10);
        Assert.Equal(WorkspaceMemberOutcome.Missing, page.Outcome);
        Assert.Equal(0, page.TotalCount);
        Assert.Empty(page.Members);
    }

    [PostgresFact]
    public async Task List_SecondPage_UsesTheSameStableOrder()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        var page = await Members(db).ListAsync(_a, _ownerMembership, 2, 3);

        Assert.Equal((WorkspaceMemberOutcome.Success, 4), (page.Outcome, page.TotalCount));
        Assert.Equal([_memberMembership], page.Members.Select(m => m.MembershipId));
    }

    [PostgresTheory]
    [InlineData(0, 10)]
    [InlineData(1, 0)]
    [InlineData(1, WorkspaceMemberLimits.MaxPageSize + 1)]
    [InlineData(int.MaxValue, WorkspaceMemberLimits.MaxPageSize)]
    public async Task List_PagingOutOfRange_IsInvalidOnlyForTheOwner(int pageNumber, int pageSize)
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        var invalid = await Members(db).ListAsync(_a, _ownerMembership, pageNumber, pageSize);
        Assert.Equal((WorkspaceMemberOutcome.Invalid, 0), (invalid.Outcome, invalid.Members.Count));

        var nonOwner = Members(db, _member, _memberSession, MemberStamp, _memberMembership, isOwner: false);
        Assert.Equal(WorkspaceMemberOutcome.Forbidden, (await nonOwner.ListAsync(_a, _memberMembership, pageNumber, pageSize)).Outcome);
    }

    [PostgresFact]
    public async Task List_NonOwnerForeignRouteOrOperator_ReturnsNothing()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        // Admitted as owner, but the stored membership is not one.
        var demoted = await Members(db, _member, _memberSession, MemberStamp, _memberMembership).ListAsync(_a, _memberMembership, 1, 10);
        Assert.Equal((WorkspaceMemberOutcome.Forbidden, 0, 0), (demoted.Outcome, demoted.Members.Count, demoted.TotalCount));

        var foreign = await Members(db, tenantId: _b).ListAsync(_b, _ownerMembership, 1, 10);
        Assert.Equal((WorkspaceMemberOutcome.Missing, 0), (foreign.Outcome, foreign.Members.Count));

        var membershipId = Guid.NewGuid();
        var platform = await Members(db, _operator, _operatorSession, OperatorStamp, membershipId).ListAsync(_a, membershipId, 1, 10);
        Assert.Equal((WorkspaceMemberOutcome.Missing, 0), (platform.Outcome, platform.Members.Count));
    }

    [PostgresFact]
    public async Task SetRoles_MatchingState_ReplacesExactSetWithOneReceiptAndIsIdempotent()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var members = Members(db);

        Assert.Equal(WorkspaceMemberOutcome.Success,
            await members.SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, [_support]));
        // The same request after a lost response finds its own result and records nothing new.
        Assert.Equal(WorkspaceMemberOutcome.Success,
            await members.SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, [_support]));

        await using var admin = Admin(database);
        Assert.Equal([_support], await AssignedAsync(admin, _a, _memberMembership));
        var receipt = Assert.Single(await admin.Set<WorkspaceAuditEvent>().Where(e => e.TenantId == _a).ToListAsync());
        Assert.Equal(("workspace_member.roles_changed", _ownerMembership, _memberMembership),
            (receipt.Action, receipt.ActorMembershipId, receipt.TargetId));
        Assert.Equal(1, await admin.Set<WorkspaceRoleAssignment>().CountAsync(a => a.TenantId == _b));
        Assert.Empty(await ReceiptsAsync(admin, _b));
    }

    [PostgresFact]
    public async Task SetRoles_EmptyAndSuspendedTarget_RemovesEveryRoleKeepingSuspension()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var members = Members(db);

        Assert.Equal(WorkspaceMemberOutcome.Success,
            await members.SetRolesAsync(_a, _ownerMembership, _idleMembership, IdleState, [_support, _held]));
        Assert.Equal(WorkspaceMemberOutcome.Success,
            await members.SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, []));

        await using var admin = Admin(database);
        Assert.Equal(new[] { _support, _held }.Order(), await AssignedAsync(admin, _a, _idleMembership));
        Assert.Empty(await AssignedAsync(admin, _a, _memberMembership));
        Assert.True((await admin.Set<WorkspaceMembership>().SingleAsync(m => m.Id == _idleMembership)).IsSuspended);
        Assert.Equal(["workspace_member.roles_changed", "workspace_member.roles_changed"], await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task SetRoles_SameNamedRoleOfAnotherWorkspace_IsInvalid()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var members = Members(db);

        // Both workspaces have a role named Support. Only the routed workspace's identifier is assignable.
        Assert.Equal(WorkspaceMemberOutcome.Invalid,
            await members.SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, [_foreignSupport]));
        Assert.Equal(WorkspaceMemberOutcome.Invalid,
            await members.SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, [_support, Guid.NewGuid()]));
        Assert.Equal(WorkspaceMemberOutcome.Success,
            await members.SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, [_support]));

        await using var admin = Admin(database);
        Assert.Equal([_support], await AssignedAsync(admin, _a, _memberMembership));
        Assert.False(await admin.Set<WorkspaceRoleAssignment>().AnyAsync(a => a.RoleId == _foreignSupport && a.TenantId == _a));
        Assert.Equal(["workspace_member.roles_changed"], await ReceiptsAsync(admin, _a));
    }

    public static TheoryData<int> MalformedRoleLists => new() { 0, 1, 2 };

    [PostgresTheory]
    [MemberData(nameof(MalformedRoleLists))]
    public async Task SetRoles_MalformedRoleList_IsInvalidOnlyForTheOwner(int kind)
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var roles = kind switch
        {
            0 => new[] { _support, _support },
            1 => new[] { Guid.Empty },
            _ => Enumerable.Range(0, WorkspaceMemberLimits.MaxRoles + 1).Select(_ => Guid.NewGuid()).ToArray()
        };

        Assert.Equal(WorkspaceMemberOutcome.Invalid,
            await Members(db).SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, roles));
        var nonOwner = Members(db, _member, _memberSession, MemberStamp, _memberMembership, isOwner: false);
        Assert.Equal(WorkspaceMemberOutcome.Forbidden,
            await nonOwner.SetRolesAsync(_a, _memberMembership, _idleMembership, IdleState, roles));

        await using var admin = Admin(database);
        Assert.Equal([_held], await AssignedAsync(admin, _a, _memberMembership));
        Assert.Empty(await ReceiptsAsync(admin, _a));
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetRoles_UnverifiedOrPendingAccount_GrantsNothingButKeepsAndRevokes(bool pending)
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        var unverified = admin.Users.Where(u => u.Id == _member || u.Id == _idle);
        if (pending)
        {
            await unverified.ExecuteUpdateAsync(s => s.SetProperty(u => u.InvitedAt, _clock.GetUtcNow().UtcDateTime));
        }
        else
        {
            await unverified.ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailConfirmed, false));
        }
        await using var db = Runtime(database);
        var members = Members(db);

        var roster = await members.ListAsync(_a, _ownerMembership, 1, 10);
        Assert.Null(Assert.Single(roster.Members, m => m.MembershipId == _memberMembership).Email);

        // Verification is required for a superset, a swap and a first role on a suspended membership.
        Assert.Equal(WorkspaceMemberOutcome.VerificationRequired,
            await members.SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, [_held, _support]));
        Assert.Equal(WorkspaceMemberOutcome.VerificationRequired,
            await members.SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, [_support]));
        Assert.Equal(WorkspaceMemberOutcome.VerificationRequired,
            await members.SetRolesAsync(_a, _ownerMembership, _idleMembership, IdleState, [_support]));
        // The existing set stays an idempotent no-op, and a stale view is still reported as stale.
        Assert.Equal(WorkspaceMemberOutcome.Success,
            await members.SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, [_held]));
        Assert.Equal(WorkspaceMemberOutcome.Stale,
            await members.SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState with { RoleIds = [] }, [_support]));
        Assert.Equal([_held], await AssignedAsync(admin, _a, _memberMembership));
        Assert.Empty(await AssignedAsync(admin, _a, _idleMembership));
        Assert.Empty(await ReceiptsAsync(admin, _a));

        // Revoking needs no verification.
        Assert.Equal(WorkspaceMemberOutcome.Success,
            await members.SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, []));

        Assert.Empty(await AssignedAsync(admin, _a, _memberMembership));
        Assert.Equal(["workspace_member.roles_changed"], await ReceiptsAsync(admin, _a));
        // Roleless admission is untouched: both memberships stay, the idle one still suspended.
        Assert.Equal(4, await admin.Set<WorkspaceMembership>().CountAsync(m => m.TenantId == _a));
        Assert.True((await admin.Set<WorkspaceMembership>().SingleAsync(m => m.Id == _idleMembership)).IsSuspended);
    }

    [PostgresFact]
    public async Task SetRoles_AccountVerifiedAtGrantTime_Applies()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        var account = admin.Users.Where(u => u.Id == _member);
        await account.ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailConfirmed, false));
        await using var db = Runtime(database);
        var members = Members(db);

        Assert.Equal(WorkspaceMemberOutcome.VerificationRequired,
            await members.SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, [_held, _support]));
        await account.ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailConfirmed, true));
        Assert.Equal(WorkspaceMemberOutcome.Success,
            await members.SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, [_held, _support]));

        Assert.Equal(new[] { _support, _held }.Order(), await AssignedAsync(admin, _a, _memberMembership));
        Assert.Equal(["workspace_member.roles_changed"], await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task SetRoles_VerificationWithdrawnWhileWaiting_RefusesGrant()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        await using var blocker = await Blocker.BeginAsync(database);
        // The account change commits while the grant waits on the target membership, so it is read after the wait.
        await blocker.ExecuteAsync($"""
            SELECT 1 FROM auth."WorkspaceMemberships" WHERE "TenantId" = '{_a}' AND "Id" = '{_memberMembership}' FOR SHARE;
            UPDATE auth."Users" SET "EmailConfirmed" = false WHERE "Id" = '{_member}';
            """);

        var write = Members(db).SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, [_held, _support]);
        await WaitForWaitersAsync(database, 1);
        await blocker.CommitAsync();

        Assert.Equal(WorkspaceMemberOutcome.VerificationRequired, await write.WaitAsync(Timeout));
        await using var admin = Admin(database);
        Assert.Equal([_held], await AssignedAsync(admin, _a, _memberMembership));
        Assert.Empty(await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task SetRoles_AccountRowLocked_AdditionIsBusyWithoutWaitingWhileRevokeApplies()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        await using var blocker = await Blocker.BeginAsync(database);
        // An account write in flight, as a deletion or administrative lock would hold it.
        await blocker.ExecuteAsync($"""SELECT 1 FROM auth."Users" WHERE "Id" = '{_member}' FOR UPDATE""");
        var members = Members(db);

        // Never waits on the account while holding the workspace: the attempt fails at once and changes nothing.
        Assert.Equal(WorkspaceMemberOutcome.Busy,
            await members.SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, [_held, _support])
                .WaitAsync(TimeSpan.FromMilliseconds(WorkspaceWriteTransaction.LockTimeoutMilliseconds / 2)));
        // A revoke never reads the account.
        Assert.Equal(WorkspaceMemberOutcome.Success,
            await members.SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, []).WaitAsync(Timeout));
        await blocker.CommitAsync();

        await using var admin = Admin(database);
        Assert.Empty(await AssignedAsync(admin, _a, _memberMembership));
        Assert.Equal(["workspace_member.roles_changed"], await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task Writes_StaleView_ChangeNothing()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var members = Members(db);

        Assert.Equal(WorkspaceMemberOutcome.Stale,
            await members.SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState with { RoleIds = [] }, [_support]));
        Assert.Equal(WorkspaceMemberOutcome.Stale,
            await members.SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState with { IsSuspended = true }, [_support]));
        Assert.Equal(WorkspaceMemberOutcome.Stale,
            await members.SuspendAsync(_a, _ownerMembership, _memberMembership, MemberState with { RoleIds = [_held, _support] }));
        Assert.Equal(WorkspaceMemberOutcome.Stale,
            await members.ResumeAsync(_a, _ownerMembership, _idleMembership, IdleState with { RoleIds = [_held] }));
        Assert.Equal(WorkspaceMemberOutcome.Stale,
            await members.RemoveAsync(_a, _ownerMembership, _memberMembership, MemberState with { RoleIds = [_held, _held] }));

        await using var admin = Admin(database);
        Assert.Equal([_held], await AssignedAsync(admin, _a, _memberMembership));
        Assert.Equal(4, await admin.Set<WorkspaceMembership>().CountAsync(m => m.TenantId == _a));
        Assert.True((await admin.Set<WorkspaceMembership>().SingleAsync(m => m.Id == _idleMembership)).IsSuspended);
        Assert.Empty(await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task SetRoles_HiddenAssignment_FailsClosedWithoutReceipt()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        var hideHeld = $"""
            CREATE POLICY hide_held ON auth."WorkspaceRoleAssignments" AS RESTRICTIVE FOR SELECT USING ("RoleId" <> '{_held}')
            """;
        await admin.Database.ExecuteSqlRawAsync(hideHeld);
        await using var db = Runtime(database);

        // A hidden assignment makes even an apparent no-op unsafe.
        foreach (var roles in new[] { new[] { _support }, [] })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => Members(db).SetRolesAsync(_a, _ownerMembership,
                _memberMembership, new WorkspaceMemberState([], false), roles));
        }
        Assert.Equal([_held], await AssignedAsync(admin, _a, _memberMembership));
        Assert.Empty(await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task SetRoles_RoleAndAssignmentBothHidden_RefusesWithoutReceipt()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await admin.Database.ExecuteSqlRawAsync("""
            CREATE POLICY hide_holders ON auth."WorkspaceRoleAssignments" AS RESTRICTIVE FOR SELECT USING (false);
            CREATE POLICY hide_roles ON auth."WorkspaceRoles" AS RESTRICTIVE FOR SELECT USING (false);
            """);
        await using var db = Runtime(database);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Members(db).SetRolesAsync(_a, _ownerMembership, _memberMembership, new WorkspaceMemberState([], false), []));
        Assert.Equal([_held], await AssignedAsync(admin, _a, _memberMembership));
        Assert.Empty(await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task SetRoles_RestrictiveDeletePolicy_RollsBackRatherThanRetainingTheRole()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        var keepHeld = $"""
            CREATE POLICY keep_held ON auth."WorkspaceRoleAssignments" AS RESTRICTIVE FOR DELETE USING ("RoleId" <> '{_held}')
            """;
        await admin.Database.ExecuteSqlRawAsync(keepHeld);
        await using var db = Runtime(database);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Members(db).SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, [_support]));

        Assert.Equal([_held], await AssignedAsync(admin, _a, _memberMembership));
        Assert.Empty(await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task SuspendAndResume_MatchingState_ToggleOnlySuspensionOncePerChange()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var members = Members(db);

        Assert.Equal(WorkspaceMemberOutcome.Success, await members.SuspendAsync(_a, _ownerMembership, _memberMembership, MemberState));
        Assert.Equal(WorkspaceMemberOutcome.Success, await members.SuspendAsync(_a, _ownerMembership, _memberMembership, MemberState));
        Assert.Equal(WorkspaceMemberOutcome.Success, await members.ResumeAsync(_a, _ownerMembership, _idleMembership, IdleState));
        Assert.Equal(WorkspaceMemberOutcome.Success, await members.ResumeAsync(_a, _ownerMembership, _idleMembership, IdleState));

        await using var admin = Admin(database);
        var member = await admin.Set<WorkspaceMembership>().SingleAsync(m => m.Id == _memberMembership);
        Assert.Equal((true, false, _member), (member.IsSuspended, member.IsOwner, member.UserId));
        Assert.Equal([_held], await AssignedAsync(admin, _a, _memberMembership));
        Assert.False((await admin.Set<WorkspaceMembership>().SingleAsync(m => m.Id == _idleMembership)).IsSuspended);
        Assert.Equal(["workspace_member.resumed", "workspace_member.suspended"], await ReceiptsAsync(admin, _a));
        // No account mutation: the stamp and session are untouched.
        Assert.Equal(MemberStamp, (await admin.Users.SingleAsync(u => u.Id == _member)).SecurityStamp);
        Assert.Null((await admin.Set<UserSession>().SingleAsync(s => s.Id == _memberSession)).RevokedAt);
    }

    [PostgresFact]
    public async Task Suspend_TakesEffectOnTheMembersNextAuthorityRead()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceMemberOutcome.Success,
            await Members(db).SuspendAsync(_a, _ownerMembership, _memberMembership, MemberState));

        await using var reader = Runtime(database);
        Assert.Null(await reader.ReadWorkspaceAuthorityAsync(_member, TenantScope.ForTenant(_a)));
        Assert.NotNull(await reader.ReadWorkspaceAuthorityAsync(_member, TenantScope.ForTenant(_b)));
    }

    [PostgresFact]
    public async Task Remove_MatchingState_DeletesMembershipAndAssignmentsOnly()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceMemberOutcome.Success,
            await Members(db).RemoveAsync(_a, _ownerMembership, _memberMembership, MemberState));
        Assert.Equal(WorkspaceMemberOutcome.NotFound,
            await Members(db).RemoveAsync(_a, _ownerMembership, _memberMembership, MemberState));

        await using var admin = Admin(database);
        Assert.False(await admin.Set<WorkspaceMembership>().AnyAsync(m => m.Id == _memberMembership));
        Assert.False(await admin.Set<WorkspaceRoleAssignment>().AnyAsync(a => a.MembershipId == _memberMembership));
        // The account, its other workspace, the role and its grants stay.
        Assert.True(await admin.Users.AnyAsync(u => u.Id == _member));
        Assert.True(await admin.Set<WorkspaceMembership>().AnyAsync(m => m.Id == _foreignMembership));
        Assert.Equal(1, await admin.Set<WorkspaceRoleAssignment>().CountAsync(a => a.TenantId == _b));
        Assert.True(await admin.Set<WorkspaceRole>().AnyAsync(r => r.Id == _held));
        var receipt = Assert.Single(await admin.Set<WorkspaceAuditEvent>().ToListAsync());
        Assert.Equal((_a, "workspace_member.removed", _memberMembership), (receipt.TenantId, receipt.Action, receipt.TargetId));
    }

    [PostgresFact]
    public async Task Remove_HiddenAssignment_CascadesWithTheMembership()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await admin.Database.ExecuteSqlRawAsync("""
            CREATE POLICY hide_holders ON auth."WorkspaceRoleAssignments" AS RESTRICTIVE FOR SELECT USING (false)
            """);
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceMemberOutcome.Success,
            await Members(db).RemoveAsync(_a, _ownerMembership, _memberMembership, new WorkspaceMemberState([], false)));

        Assert.False(await admin.Set<WorkspaceRoleAssignment>().AnyAsync(a => a.MembershipId == _memberMembership));
        Assert.Equal(["workspace_member.removed"], await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task Remove_BlockedByPolicy_RollsBackWithoutReceipt()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await admin.Database.ExecuteSqlRawAsync("""
            CREATE POLICY block_removal ON auth."WorkspaceMemberships" AS RESTRICTIVE FOR DELETE USING (false)
            """);
        await using var db = Runtime(database);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Members(db).RemoveAsync(_a, _ownerMembership, _memberMembership, MemberState));

        Assert.True(await admin.Set<WorkspaceMembership>().AnyAsync(m => m.Id == _memberMembership));
        Assert.Empty(await ReceiptsAsync(admin, _a));
    }

    [PostgresTheory]
    [InlineData("workspace_member.removed")]
    [InlineData("workspace_member.roles_changed")]
    [InlineData("workspace_member.suspended")]
    [InlineData("workspace_member.resumed")]
    public async Task Writes_AuditRejected_RollBackTheChange(string action)
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        // DDL takes no parameters; the action is one of the constant codes above.
        var rejectAction = $"""ALTER TABLE audit."WorkspaceAuditEvents" ADD CHECK ("Action" <> '{action}')""";
        await admin.Database.ExecuteSqlRawAsync(rejectAction);
        await using var db = Runtime(database);
        var members = Members(db);

        var error = await Assert.ThrowsAsync<PostgresException>(() => action switch
        {
            "workspace_member.removed" => members.RemoveAsync(_a, _ownerMembership, _memberMembership, MemberState),
            "workspace_member.roles_changed" => members.SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, [_support]),
            "workspace_member.suspended" => members.SuspendAsync(_a, _ownerMembership, _memberMembership, MemberState),
            _ => members.ResumeAsync(_a, _ownerMembership, _idleMembership, IdleState)
        });

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        var member = await admin.Set<WorkspaceMembership>().SingleAsync(m => m.Id == _memberMembership);
        Assert.False(member.IsSuspended);
        Assert.True((await admin.Set<WorkspaceMembership>().SingleAsync(m => m.Id == _idleMembership)).IsSuspended);
        Assert.Equal([_held], await AssignedAsync(admin, _a, _memberMembership));
        Assert.Empty(await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task Writes_SelfOwnerOrRevokedOwner_AreProtected()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var members = Members(db);
        var ownerState = new WorkspaceMemberState([], false);

        foreach (var target in new[] { _ownerMembership, _revokedMembership })
        {
            Assert.Equal(WorkspaceMemberOutcome.Protected,
                await members.SetRolesAsync(_a, _ownerMembership, target, ownerState, [_support]));
            Assert.Equal(WorkspaceMemberOutcome.Protected, await members.SuspendAsync(_a, _ownerMembership, target, ownerState));
            Assert.Equal(WorkspaceMemberOutcome.Protected, await members.ResumeAsync(_a, _ownerMembership, target, ownerState));
            Assert.Equal(WorkspaceMemberOutcome.Protected, await members.RemoveAsync(_a, _ownerMembership, target, ownerState));
        }

        await using var admin = Admin(database);
        Assert.Equal(2, await admin.Set<WorkspaceMembership>().CountAsync(m => m.TenantId == _a && m.IsOwner && !m.IsSuspended));
        Assert.False(await admin.Set<WorkspaceRoleAssignment>().AnyAsync(a => a.MembershipId == _ownerMembership || a.MembershipId == _revokedMembership));
        Assert.Empty(await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task Writes_NonOwnerOperatorWrongMembershipOrForeignTarget_AreDeniedWithoutWriting()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        // Admitted as an owner, then found to be a plain member under the lock.
        var member = Members(db, _member, _memberSession, MemberStamp, _memberMembership);
        Assert.Equal(WorkspaceMemberOutcome.Forbidden, await member.SuspendAsync(_a, _memberMembership, _idleMembership, IdleState));
        Assert.Equal(WorkspaceMemberOutcome.Forbidden, await member.RemoveAsync(_a, _memberMembership, _idleMembership, IdleState));

        // A platform operator has no membership, so its global role grants nothing here.
        var membershipId = Guid.NewGuid();
        var platform = Members(db, _operator, _operatorSession, OperatorStamp, membershipId);
        Assert.Equal(WorkspaceMemberOutcome.Missing, await platform.RemoveAsync(_a, membershipId, _memberMembership, MemberState));
        Assert.Equal(WorkspaceMemberOutcome.Missing,
            await platform.SetRolesAsync(_a, membershipId, _memberMembership, MemberState, [_support]));

        // The admitted membership must be the one the form was opened with.
        Assert.Equal(WorkspaceMemberOutcome.Forbidden,
            await Members(db).RemoveAsync(_a, Guid.NewGuid(), _memberMembership, MemberState));
        // A route for another workspace never reaches its members.
        Assert.Equal(WorkspaceMemberOutcome.Missing,
            await Members(db, tenantId: _b).RemoveAsync(_b, _ownerMembership, _foreignMembership, MemberState));
        // Another workspace's membership is not found through this workspace's route.
        Assert.Equal(WorkspaceMemberOutcome.NotFound,
            await Members(db).RemoveAsync(_a, _ownerMembership, _foreignMembership, new WorkspaceMemberState([_foreignSupport], false)));
        Assert.Equal(WorkspaceMemberOutcome.NotFound,
            await Members(db).SuspendAsync(_a, _ownerMembership, Guid.NewGuid(), MemberState));

        await using var admin = Admin(database);
        Assert.Equal(5, await admin.Set<WorkspaceMembership>().CountAsync());
        Assert.False(await admin.Set<WorkspaceMembership>().AnyAsync(m => m.Id == _idleMembership && !m.IsSuspended));
        Assert.False(await admin.Set<WorkspaceAuditEvent>().AnyAsync());
    }

    [PostgresFact]
    public async Task Write_ActorOwnershipRevokedWhileWaiting_IsMissing()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        await using var blocker = await Blocker.BeginAsync(database);
        var lockId = Guid.NewGuid();
        await blocker.ExecuteAsync($"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{_a}' FOR UPDATE""");
        await blocker.ExecuteAsync($"""
            INSERT INTO audit."AuditEvents" ("Id", "Action", "CreatedAt") VALUES ('{lockId}', 'AdminLockUser', now());
            INSERT INTO auth."OwnershipRevocations" ("UserId", "LockId") VALUES ('{_owner}', '{lockId}');
            """);

        var remove = Members(db).RemoveAsync(_a, _ownerMembership, _memberMembership, MemberState);
        await WaitForWaitersAsync(database, 1);
        await blocker.CommitAsync();

        Assert.Equal(WorkspaceMemberOutcome.Missing, await remove.WaitAsync(Timeout));
        await using var admin = Admin(database);
        Assert.True(await admin.Set<WorkspaceMembership>().AnyAsync(m => m.Id == _memberMembership));
        Assert.Empty(await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task Operations_RevokedOwnerAsActor_AreMissing()
    {
        await using var database = await SeedAsync();
        var session = Guid.NewGuid();
        await using (var seed = Admin(database))
        {
            seed.Add(Session(session, _revoked, _clock.GetUtcNow().UtcDateTime));
            await seed.SaveChangesAsync();
        }
        await using var db = Runtime(database);
        // Admitted before the incident; the stored ownership is no longer recoverable.
        var revoked = Members(db, _revoked, session, "revoked-stamp", _revokedMembership);

        var list = await revoked.ListAsync(_a, _revokedMembership, 1, 10);
        Assert.Equal((WorkspaceMemberOutcome.Missing, 0), (list.Outcome, list.Members.Count));
        Assert.Equal(WorkspaceMemberOutcome.Missing,
            await revoked.RemoveAsync(_a, _revokedMembership, _memberMembership, MemberState));
        Assert.Equal(WorkspaceMemberOutcome.Missing,
            await revoked.SetRolesAsync(_a, _revokedMembership, _memberMembership, MemberState, []));

        await using var admin = Admin(database);
        Assert.Equal([_held], await AssignedAsync(admin, _a, _memberMembership));
        Assert.Empty(await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task Write_TargetDeletedWhileWaiting_IsNotFound()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        await using var blocker = await Blocker.BeginAsync(database);
        // Account deletion removes memberships without the workspace lock; only the target lock orders it.
        await blocker.ExecuteAsync($"""
            DELETE FROM auth."WorkspaceMemberships" WHERE "TenantId" = '{_a}' AND "Id" = '{_memberMembership}'
            """);

        var write = Members(db).SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, [_support]);
        await WaitForWaitersAsync(database, 1);
        await blocker.CommitAsync();

        Assert.Equal(WorkspaceMemberOutcome.NotFound, await write.WaitAsync(Timeout));
        await using var admin = Admin(database);
        Assert.False(await admin.Set<WorkspaceRoleAssignment>().AnyAsync(a => a.MembershipId == _memberMembership));
        Assert.Empty(await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task Write_ActorSessionRevokedWhileWaiting_IsMissing()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""UPDATE auth."Sessions" SET "RevokedAt" = now() WHERE "Id" = '{_ownerSession}'""");

        var suspend = Members(db).SuspendAsync(_a, _ownerMembership, _memberMembership, MemberState);
        await WaitForWaitersAsync(database, 1);
        await blocker.CommitAsync();

        Assert.Equal(WorkspaceMemberOutcome.Missing, await suspend.WaitAsync(Timeout));
        await using var admin = Admin(database);
        Assert.False((await admin.Set<WorkspaceMembership>().SingleAsync(m => m.Id == _memberMembership)).IsSuspended);
    }

    [PostgresFact]
    public async Task Write_TargetPromotedWhileWaiting_IsProtected()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""
            UPDATE auth."WorkspaceMemberships" SET "Owner" = true WHERE "TenantId" = '{_a}' AND "Id" = '{_memberMembership}'
            """);

        var remove = Members(db).RemoveAsync(_a, _ownerMembership, _memberMembership, MemberState);
        await WaitForWaitersAsync(database, 1);
        await blocker.CommitAsync();

        Assert.Equal(WorkspaceMemberOutcome.Protected, await remove.WaitAsync(Timeout));
        await using var admin = Admin(database);
        Assert.True(await admin.Set<WorkspaceMembership>().AnyAsync(m => m.Id == _memberMembership));
    }

    [PostgresFact]
    public async Task SetRoles_ConcurrentFromSameView_SecondIsStale()
    {
        await using var database = await SeedAsync();
        await using var first = Runtime(database);
        await using var second = Runtime(database);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{_a}' FOR UPDATE""");

        var writes = new[]
        {
            Members(first).SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, [_support]),
            Members(second).SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, [])
        };
        await WaitForWaitersAsync(database, 2);
        await blocker.CommitAsync();
        var outcomes = await Task.WhenAll(writes).WaitAsync(Timeout);

        Assert.Equal(new[] { WorkspaceMemberOutcome.Success, WorkspaceMemberOutcome.Stale }.Order(), outcomes.Order());
        await using var admin = Admin(database);
        Assert.Equal(outcomes[0] == WorkspaceMemberOutcome.Success ? new[] { _support } : Array.Empty<Guid>(),
            await AssignedAsync(admin, _a, _memberMembership));
        Assert.Equal(["workspace_member.roles_changed"], await ReceiptsAsync(admin, _a));
    }

    [PostgresFact]
    public async Task SuspendAndRemove_ConcurrentFromSameView_OnlyOneApplies()
    {
        await using var database = await SeedAsync();
        await using var first = Runtime(database);
        await using var second = Runtime(database);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{_a}' FOR UPDATE""");

        var suspend = Members(first).SuspendAsync(_a, _ownerMembership, _memberMembership, MemberState);
        var remove = Members(second).RemoveAsync(_a, _ownerMembership, _memberMembership, MemberState);
        await WaitForWaitersAsync(database, 2);
        await blocker.CommitAsync();
        var outcomes = await Task.WhenAll(suspend, remove).WaitAsync(Timeout);

        await using var admin = Admin(database);
        var receipts = await ReceiptsAsync(admin, _a);
        if (outcomes[0] == WorkspaceMemberOutcome.Success)
        {
            Assert.Equal(WorkspaceMemberOutcome.Stale, outcomes[1]);
            Assert.True((await admin.Set<WorkspaceMembership>().SingleAsync(m => m.Id == _memberMembership)).IsSuspended);
            Assert.Equal(["workspace_member.suspended"], receipts);
        }
        else
        {
            Assert.Equal((WorkspaceMemberOutcome.NotFound, WorkspaceMemberOutcome.Success), (outcomes[0], outcomes[1]));
            Assert.False(await admin.Set<WorkspaceMembership>().AnyAsync(m => m.Id == _memberMembership));
            Assert.Equal(["workspace_member.removed"], receipts);
        }
    }

    [PostgresFact]
    public async Task Write_TargetInFlightWrite_WaitsForItThenApplies()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        await using var blocker = await Blocker.BeginAsync(database);
        // The target's own workspace write holds its membership FOR SHARE until it commits.
        await blocker.ExecuteAsync($"""
            SELECT 1 FROM auth."WorkspaceMemberships" WHERE "TenantId" = '{_a}' AND "Id" = '{_memberMembership}' FOR SHARE
            """);

        var remove = Members(db).RemoveAsync(_a, _ownerMembership, _memberMembership, MemberState);
        await WaitForWaitersAsync(database, 1);
        await blocker.CommitAsync();

        Assert.Equal(WorkspaceMemberOutcome.Success, await remove.WaitAsync(Timeout));
    }

    [PostgresFact]
    public async Task Operations_LeaveNoScopeOnThePooledConnection()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database, reuseScope: true);

        Assert.Equal(WorkspaceMemberOutcome.Success, (await Members(db).ListAsync(_a, _ownerMembership, 1, 10)).Outcome);
        Assert.Equal(0, await db.Set<WorkspaceMembership>().CountAsync());
        Assert.Equal(WorkspaceMemberOutcome.Protected,
            await Members(db).RemoveAsync(_a, _ownerMembership, _revokedMembership, new WorkspaceMemberState([], false)));
        Assert.Equal(0, await db.Set<WorkspaceMembership>().CountAsync());
        Assert.Equal(WorkspaceMemberOutcome.Success,
            await Members(db).SetRolesAsync(_a, _ownerMembership, _memberMembership, MemberState, [_support]));
        Assert.Equal(0, await db.Set<WorkspaceRoleAssignment>().CountAsync());
    }

    [PostgresFact]
    public async Task Delegate_LosesDelegationWhileWaiting_CannotRestoreSuspendedMember()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await admin.Set<WorkspaceMembership>().Where(m => m.TenantId == _a && m.Id == _idleMembership)
            .ExecuteUpdateAsync(setters => setters.SetProperty(m => m.SuspendedByDelegate, true));
        admin.Add(new WorkspaceRolePermission { TenantId = _a, RoleId = _held, Permission = AppPermissions.WorkspaceMembers.Manage });
        await admin.SaveChangesAsync();
        await using var db = Runtime(database);
        var http = new DefaultHttpContext();
        http.Features.Set(new ValidatedSession(_member, _memberSession, HashHelper.Sha256(MemberStamp)));
        var admission = new WorkspaceAdmission();
        admission.Bind(Assert.IsType<WorkspaceAuthority>(await db.ReadWorkspaceAuthorityAsync(_member, TenantScope.ForTenant(_a))));
        var accessor = new HttpContextAccessor { HttpContext = http };
        var service = new WorkspaceMemberService(db, _clock, admission, accessor);
        var catalog = await new WorkspaceRoleService(db, _clock, admission, accessor).ListAsync(_a, _memberMembership);
        var state = IdleState with { RoleRevision = catalog.Revision };
        Assert.True((await service.ListAsync(_a, _memberMembership, 1, 10)).Members.Single(m => m.MembershipId == _idleMembership).CanManage);

        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""
            SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{_a}' FOR UPDATE;
            DELETE FROM auth."WorkspaceRolePermissions" WHERE "TenantId" = '{_a}' AND "RoleId" = '{_held}'
            """);
        var restore = service.ResumeAsync(_a, _memberMembership, _idleMembership, state);
        await WaitForWaitersAsync(database, 1);
        await blocker.CommitAsync();
        Assert.Equal(WorkspaceMemberOutcome.Forbidden, await restore.WaitAsync(Timeout));
        Assert.True(await admin.Set<WorkspaceMembership>().AnyAsync(m => m.Id == _idleMembership && m.IsSuspended));
        Assert.False(await admin.Set<WorkspaceAuditEvent>().AnyAsync(e => e.ActorMembershipId == _memberMembership));
    }

    private WorkspaceMemberService Members(MyProjectDbContext db, Guid? userId = null, Guid? sessionId = null,
        string stamp = OwnerStamp, Guid? membershipId = null, bool isOwner = true, Guid? tenantId = null)
    {
        var account = userId ?? _owner;
        var http = new DefaultHttpContext();
        http.Features.Set(new ValidatedSession(account, sessionId ?? _ownerSession, HashHelper.Sha256(stamp)));
        var admission = new WorkspaceAdmission();
        admission.Bind(new WorkspaceAuthority(tenantId ?? _a, "A", account, membershipId ?? _ownerMembership, isOwner,
            0, FrozenSet<Guid>.Empty, FrozenSet<string>.Empty));
        return new WorkspaceMemberService(db, _clock, admission, new HttpContextAccessor { HttpContext = http });
    }

    /// <summary>
    /// A: the owner, a revoked owner (ownership revoked by an incident and never reapproved), a member holding Held
    /// and a suspended roleless member. Roles Support and Held. B: owned by the member, holding B's own role, also
    /// named Support. The operator holds no membership.
    /// </summary>
    private async Task<PostgresRestrictedRoleDatabase> SeedAsync()
    {
        var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        try
        {
            await using var db = Admin(database);
            var now = _clock.GetUtcNow().UtcDateTime;
            var incident = Guid.NewGuid();
            db.AddRange(
                User(_owner, "owner", OwnerStamp),
                User(_member, "member", MemberStamp),
                User(_idle, "idle", "idle-stamp"),
                User(_revoked, "revoked", "revoked-stamp"),
                User(_operator, "operator", OperatorStamp),
                Session(_ownerSession, _owner, now),
                Session(_memberSession, _member, now),
                Session(_operatorSession, _operator, now),
                new AuditEvent { Id = incident, Action = "AdminLockUser", CreatedAt = now },
                new OwnershipRevocation { UserId = _revoked, LockId = incident },
                new WorkspaceInstallation { DefaultWorkspaceId = _a, Multiple = true },
                new Workspace { Id = _a, Name = "A", Status = WorkspaceStatus.Active },
                new Workspace { Id = _b, Name = "B", Status = WorkspaceStatus.Active },
                new WorkspaceMembership { TenantId = _a, Id = _ownerMembership, UserId = _owner, IsOwner = true },
                new WorkspaceMembership { TenantId = _a, Id = _revokedMembership, UserId = _revoked, IsOwner = true },
                new WorkspaceMembership { TenantId = _a, Id = _memberMembership, UserId = _member },
                new WorkspaceMembership { TenantId = _a, Id = _idleMembership, UserId = _idle, IsSuspended = true },
                new WorkspaceMembership { TenantId = _b, Id = _foreignMembership, UserId = _member, IsOwner = true },
                new WorkspaceRole { TenantId = _a, Id = _support, Name = "Support", NormalizedName = "SUPPORT", Rank = 0 },
                new WorkspaceRole { TenantId = _a, Id = _held, Name = "Held", NormalizedName = "HELD", Rank = 10 },
                new WorkspaceRole { TenantId = _b, Id = _foreignSupport, Name = "Support", NormalizedName = "SUPPORT", Rank = 0 },
                new WorkspaceRoleAssignment { TenantId = _a, MembershipId = _memberMembership, RoleId = _held },
                new WorkspaceRoleAssignment { TenantId = _b, MembershipId = _foreignMembership, RoleId = _foreignSupport });
            await db.SaveChangesAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private static ApplicationUser User(Guid id, string name, string stamp) => new()
    {
        Id = id,
        UserName = name,
        NormalizedUserName = name.ToUpperInvariant(),
        Email = $"{name}@example.test",
        NormalizedEmail = $"{name}@example.test".ToUpperInvariant(),
        EmailConfirmed = true,
        SecurityStamp = stamp
    };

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

    private static async Task<Guid[]> AssignedAsync(MyProjectDbContext admin, Guid tenantId, Guid membershipId) =>
        (await admin.Set<WorkspaceRoleAssignment>()
            .Where(a => a.TenantId == tenantId && a.MembershipId == membershipId)
            .Select(a => a.RoleId)
            .ToListAsync())
        .Order()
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
