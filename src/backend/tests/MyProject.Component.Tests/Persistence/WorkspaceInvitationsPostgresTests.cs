using System.Collections.Frozen;
using System.Data.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Application.Tenancy.Invitations;
using MyProject.Application.Tenancy.Members;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Infrastructure.Tenancy.Invitations;
using MyProject.Infrastructure.Tenancy.Members;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// Workspace-only invitations, run by the restricted runtime login against every forced row security artifact. Owners
/// issue, list and revoke under the workspace lock without learning which accounts exist. The addressed verified
/// account alone sees the invitation and joins once, with explicit consent, after the recipient, inviting owner,
/// workspace and role are rechecked from state read after the last wait. Every rejected acceptance is
/// <see cref="WorkspaceInvitationOutcome.Missing"/> and changes nothing.
/// </summary>
public sealed class WorkspaceInvitationsPostgresTests
{
    private const string OwnerStamp = "owner-stamp";
    private const string MemberStamp = "member-stamp";
    private const string RecipientStamp = "recipient-stamp";
    private const string OtherStamp = "other-stamp";
    private const string RecipientEmail = "recipient@example.com";
    private const string OwnerEmail = "owner@example.com";
    private const string UnverifiedEmail = "unverified@example.com";
    private const string OtherEmail = "other@example.com";
    private const string MovedEmail = "moved@example.com";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _member = Guid.NewGuid();
    private readonly Guid _recipient = Guid.NewGuid();
    private readonly Guid _unverified = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();
    private readonly Guid _ownerSession = Guid.NewGuid();
    private readonly Guid _memberSession = Guid.NewGuid();
    private readonly Guid _recipientSession = Guid.NewGuid();
    private readonly Guid _otherSession = Guid.NewGuid();
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _ownerMembership = Guid.NewGuid();
    private readonly Guid _memberMembership = Guid.NewGuid();
    private readonly Guid _bOwnerMembership = Guid.NewGuid();
    private readonly Guid _support = Guid.NewGuid();
    private readonly Guid _foreign = Guid.NewGuid();

    public enum Rejection
    {
        OtherAccountsSession,
        ConsentOtherRole,
        ConsentNoRole,
        ConsentOtherWorkspace,
        UnknownInvitation,
        Revoked,
        Expired,
        EmailChanged,
        Unverified,
        PendingAdminInvitation,
        AdministrativeLock,
        LockIncidentAfterIssuance,
        SessionRevoked,
        StampRotated,
        SessionExpired,
        InviterDemoted,
        InviterSuspended,
        InviterLocked,
        InviterRemoved,
        WorkspaceSuspended,
        RoleGainedGrant,
        RoleRenamed,
        RoleReranked,
        AlreadyMember,
        SuspendedMember
    }

    [PostgresFact]
    public async Task Issue_VerifiedAccount_BindsRecipientSnapshotsRoleAndRecordsReceipt()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database, reuseScope: true);

        var issued = await Invitations(db).IssueAsync(_a, _ownerMembership, "Recipient@Example.com", _support);

        Assert.Equal(WorkspaceInvitationOutcome.Success, issued.Outcome);
        var id = Assert.NotNull(issued.InvitationId);
        // The scope ended with the transaction, also on the reused connection.
        Assert.Equal(0, await db.Set<WorkspaceInvitation>().CountAsync());
        await using var verify = Admin(database);
        var stored = await verify.Set<WorkspaceInvitation>().AsNoTracking().SingleAsync();
        Assert.Equal((_a, id, RecipientEmail.ToUpperInvariant(), (Guid?)_recipient, _ownerMembership, "A"),
            (stored.TenantId, stored.Id, stored.NormalizedEmail, stored.RecipientUserId, stored.InviterMembershipId,
                stored.WorkspaceName));
        Assert.Equal(((Guid?)_support, "Support", (int?)0), (stored.RoleId, stored.RoleName, stored.RoleRank));
        Assert.Equal([AppPermissions.Roles.View], stored.RolePermissions ?? []);
        Assert.Equal((Now, Now.AddHours(72)), (stored.CreatedAt, stored.ExpiresAt));
        var receipt = await verify.Set<WorkspaceAuditEvent>().SingleAsync();
        Assert.Equal((_a, _ownerMembership, WorkspaceInvitationService.IssuedAction, (Guid?)id),
            (receipt.TenantId, receipt.ActorMembershipId, receipt.Action, receipt.TargetId));

        var list = await Invitations(db).ListAsync(_a, _ownerMembership);
        Assert.Equal(WorkspaceInvitationOutcome.Success, list.Outcome);
        Assert.Equal([new PendingWorkspaceInvitation(id, RecipientEmail.ToUpperInvariant(), _support, "Support", Now.AddHours(72))],
            list.Invitations);
        Assert.Equal([new ReceivedWorkspaceInvitation(id, _a, "A", _support, "Support", Now.AddHours(72))],
            await Invitations(db, _recipient, _recipientSession, RecipientStamp).ListMineAsync());
    }

    [PostgresFact]
    public async Task Issue_UnverifiedUnknownOrRegisteredAddress_LooksIdenticalToTheOwner()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var service = Invitations(db);

        var outcomes = new[]
        {
            await service.IssueAsync(_a, _ownerMembership, RecipientEmail, null),
            await service.IssueAsync(_a, _ownerMembership, UnverifiedEmail, null),
            await service.IssueAsync(_a, _ownerMembership, "nobody@example.com", null)
        };

        Assert.All(outcomes, o => Assert.Equal(WorkspaceInvitationOutcome.Success, o.Outcome));
        var list = await service.ListAsync(_a, _ownerMembership);
        Assert.Equal(3, list.Invitations.Count);
        Assert.All(list.Invitations, i => Assert.Equal((null, null, Now.AddHours(72)), (i.RoleId, i.RoleName, i.ExpiresAt)));
        // Repeating any of them is refused the same way, whether or not an account uses the address.
        Assert.Equal(WorkspaceInvitationOutcome.Duplicate, (await service.IssueAsync(_a, _ownerMembership, UnverifiedEmail, null)).Outcome);
        Assert.Equal(WorkspaceInvitationOutcome.Duplicate, (await service.IssueAsync(_a, _ownerMembership, "NOBODY@example.com", null)).Outcome);

        await using var verify = Admin(database);
        Assert.Equal(new Guid?[] { _recipient, null, null }.Order(),
            (await verify.Set<WorkspaceInvitation>().Select(i => i.RecipientUserId).ToListAsync()).Order());
        // The unverified account is never offered the invitation, even after verifying its address.
        await ExecuteAdminAsync(database, $"""UPDATE auth."Users" SET "EmailConfirmed" = true WHERE "Id" = '{_unverified}'""");
        Assert.Empty(await Invitations(db, _unverified, Guid.NewGuid(), "x").ListMineAsync());
    }

    [PostgresFact]
    public async Task Issue_ExistingMember_CannotRedeemAfterRemoval()
    {
        await using var database = await SeedAsync();
        await ExecuteAdminAsync(database, $"""
            INSERT INTO auth."WorkspaceMemberships" ("TenantId", "Id", "UserId", "Owner", "Suspended")
            VALUES ('{_a}', '{Guid.NewGuid()}', '{_recipient}', false, false)
            """);
        var id = await IssueAsync(database);
        await ExecuteAdminAsync(database, $"""DELETE FROM auth."WorkspaceMemberships" WHERE "TenantId" = '{_a}' AND "UserId" = '{_recipient}'""");
        await using var db = Runtime(database);
        Assert.Empty(await Invitations(db, _recipient, _recipientSession, RecipientStamp).ListMineAsync());
        Assert.Equal(WorkspaceInvitationOutcome.Missing, await AcceptAsync(db, id));
    }

    [PostgresFact]
    public async Task SwitchToSingleWorkspace_HidesOtherInvitationsAndBlocksDirectAcceptance()
    {
        await using var database = await SeedAsync();
        var id = await IssueAsync(database);
        await ExecuteAdminAsync(database, $"""
            UPDATE auth."WorkspaceInstallation" SET "DefaultWorkspaceId" = '{_b}', "Multiple" = false
            """);
        await using var db = Runtime(database);
        Assert.Empty(await Invitations(db, _recipient, _recipientSession, RecipientStamp).ListMineAsync());
        Assert.Equal(WorkspaceInvitationOutcome.Missing, await AcceptAsync(db, id));
    }

    [PostgresFact]
    public async Task Issue_OwnAddress_IsInvalidAndStoresNothing()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceInvitationOutcome.Invalid,
            (await Invitations(db).IssueAsync(_a, _ownerMembership, "OWNER@example.com", null)).Outcome);

        await using var verify = Admin(database);
        Assert.False(await verify.Set<WorkspaceInvitation>().AnyAsync());
        Assert.False(await verify.Set<WorkspaceAuditEvent>().AnyAsync());
    }

    [PostgresTheory]
    [InlineData("")]
    [InlineData("no-at-sign")]
    [InlineData("two@@example.com")]
    [InlineData("@example.com")]
    [InlineData("user@")]
    [InlineData(" recipient@example.com")]
    [InlineData("recipient@example.com\n")]
    public async Task Issue_UnusableAddress_IsInvalid(string email)
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceInvitationOutcome.Invalid, (await Invitations(db).IssueAsync(_a, _ownerMembership, email, null)).Outcome);
        await using var verify = Admin(database);
        Assert.False(await verify.Set<WorkspaceInvitation>().AnyAsync());
    }

    [PostgresFact]
    public async Task Issue_RoleOfAnotherWorkspaceOrUnknown_IsNotFound()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceInvitationOutcome.NotFound,
            (await Invitations(db).IssueAsync(_a, _ownerMembership, RecipientEmail, _foreign)).Outcome);
        Assert.Equal(WorkspaceInvitationOutcome.NotFound,
            (await Invitations(db).IssueAsync(_a, _ownerMembership, RecipientEmail, Guid.NewGuid())).Outcome);
        await using var verify = Admin(database);
        Assert.False(await verify.Set<WorkspaceInvitation>().AnyAsync());
    }

    [PostgresFact]
    public async Task OwnerOperations_NonOwnerStaleOrForeignCaller_AreRefusedWithoutChanges()
    {
        await using var database = await SeedAsync();
        var id = await IssueAsync(database);
        await using var db = Runtime(database);

        var member = Invitations(db, _member, _memberSession, MemberStamp, _memberMembership, isOwner: false);
        Assert.Equal(WorkspaceInvitationOutcome.Forbidden, (await member.IssueAsync(_a, _memberMembership, OtherEmail, null)).Outcome);
        Assert.Equal(WorkspaceInvitationOutcome.Forbidden, (await member.ListAsync(_a, _memberMembership)).Outcome);
        Assert.Equal(WorkspaceInvitationOutcome.Forbidden, await member.RevokeAsync(_a, _memberMembership, id));

        // An admission claiming ownership is rechecked under lock.
        var claimed = Invitations(db, _member, _memberSession, MemberStamp, _memberMembership);
        Assert.Equal(WorkspaceInvitationOutcome.Forbidden, (await claimed.IssueAsync(_a, _memberMembership, OtherEmail, null)).Outcome);
        Assert.Equal(WorkspaceInvitationOutcome.Forbidden, await claimed.RevokeAsync(_a, _memberMembership, id));

        // Another workspace's owner cannot reach A's invitations through its own route.
        var foreign = Invitations(db, _other, _otherSession, OtherStamp, _bOwnerMembership, tenantId: _b);
        Assert.Equal(WorkspaceInvitationOutcome.NotFound, await foreign.RevokeAsync(_b, _bOwnerMembership, id));
        Assert.Empty((await foreign.ListAsync(_b, _bOwnerMembership)).Invitations);
        Assert.Equal(WorkspaceInvitationOutcome.Missing, (await foreign.IssueAsync(_a, _bOwnerMembership, OtherEmail, null)).Outcome);

        var revokedSession = Invitations(db);
        await ExecuteAdminAsync(database, $"""UPDATE auth."Sessions" SET "RevokedAt" = '{Now:O}' WHERE "Id" = '{_ownerSession}'""");
        var before = await SnapshotAsync(database);
        Assert.Equal(WorkspaceInvitationOutcome.Missing, (await revokedSession.IssueAsync(_a, _ownerMembership, OtherEmail, null)).Outcome);
        Assert.Equal(WorkspaceInvitationOutcome.Missing, await revokedSession.RevokeAsync(_a, _ownerMembership, id));
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Issue_ExpiredInvitationForTheAddress_IsReplacedWithBothReceipts()
    {
        await using var database = await SeedAsync();
        var expired = await IssueAsync(database);
        _clock.Advance(TimeSpan.FromHours(72));
        await using var db = Runtime(database);

        Assert.Empty((await Invitations(db).ListAsync(_a, _ownerMembership)).Invitations);
        Assert.Empty(await Invitations(db, _recipient, _recipientSession, RecipientStamp).ListMineAsync());
        var issued = await Invitations(db).IssueAsync(_a, _ownerMembership, RecipientEmail, null);

        Assert.Equal(WorkspaceInvitationOutcome.Success, issued.Outcome);
        await using var verify = Admin(database);
        Assert.Equal(issued.InvitationId, await verify.Set<WorkspaceInvitation>().Select(i => i.Id).SingleAsync());
        Assert.Equal(
            new[] { (WorkspaceInvitationService.ExpiredAction, (Guid?)expired), (WorkspaceInvitationService.IssuedAction, expired), (WorkspaceInvitationService.IssuedAction, issued.InvitationId) }
                .Order(),
            (await verify.Set<WorkspaceAuditEvent>().Select(e => new { e.Action, e.TargetId }).ToListAsync())
                .Select(e => (e.Action, e.TargetId)).Order());
    }

    [PostgresFact]
    public async Task Revoke_Owner_RemovesTheInvitationOnceWithAReceipt()
    {
        await using var database = await SeedAsync();
        var id = await IssueAsync(database);
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceInvitationOutcome.Success, await Invitations(db).RevokeAsync(_a, _ownerMembership, id));
        Assert.Equal(WorkspaceInvitationOutcome.NotFound, await Invitations(db).RevokeAsync(_a, _ownerMembership, id));

        await using var verify = Admin(database);
        Assert.False(await verify.Set<WorkspaceInvitation>().AnyAsync());
        Assert.Equal(1, await verify.Set<WorkspaceAuditEvent>()
            .CountAsync(e => e.Action == WorkspaceInvitationService.RevokedAction && e.TargetId == id));
        Assert.Equal(WorkspaceInvitationOutcome.Missing, await AcceptAsync(db, id));
    }

    [PostgresFact]
    public async Task RowSecurity_PendingInvitations_VisibleOnlyToTheOwnerWorkflowRedemptionOrRecipient()
    {
        await using var database = await SeedAsync();
        var id = await IssueAsync(database);
        await using var db = Runtime(database, retry: false);

        foreach (var (tenant, account) in new (Guid?, Guid?)[] { (null, null), (_a, null), (_b, null), (null, _other), (null, _owner) })
        {
            await using var denied = await db.Database.BeginTransactionAsync();
            if (tenant is { } t) await DirectoryTransaction.BindWorkspaceAsync(db, t, CancellationToken.None);
            if (account is { } u) await DirectoryTransaction.BindAccountReadAsync(db, u, CancellationToken.None);
            Assert.Empty(await db.Set<WorkspaceInvitation>().ToListAsync());
        }

        await using (var recipient = await db.Database.BeginTransactionAsync())
        {
            await DirectoryTransaction.BindAccountReadAsync(db, _recipient, CancellationToken.None);
            Assert.Equal(id, await db.Set<WorkspaceInvitation>().Select(i => i.Id).SingleAsync());
            Assert.Empty(await db.Set<Workspace>().ToListAsync());
        }
        // An account-scoped writer, as account deletion binds one, cannot change or consume the invitation.
        await using (var writer = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
        {
            await DirectoryTransaction.BindDeletionAsync(db, _recipient, CancellationToken.None);
            Assert.Equal(id, await db.Set<WorkspaceInvitation>().Select(i => i.Id).SingleAsync());
            Assert.Equal(0, await db.Set<WorkspaceInvitation>().ExecuteDeleteAsync());
            Assert.Equal(0, await db.Set<WorkspaceInvitation>()
                .ExecuteUpdateAsync(setters => setters.SetProperty(i => i.WorkspaceName, "Other")));
        }

        // A non-owner membership bound as the owner sees nothing and cannot insert.
        await using (var member = await db.Database.BeginTransactionAsync())
        {
            await DirectoryTransaction.BindWorkspaceAsync(db, _a, CancellationToken.None);
            await DirectoryTransaction.BindInvitationOwnerAsync(db, _a, _memberMembership, CancellationToken.None);
            Assert.Empty(await db.Set<WorkspaceInvitation>().ToListAsync());
            Assert.Equal(0, await db.Set<WorkspaceInvitation>().ExecuteDeleteAsync());
            var denied = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync($"""
                INSERT INTO auth."WorkspaceInvitations" ("TenantId", "Id", "NormalizedEmail", "InviterMembershipId",
                    "WorkspaceName", "CreatedAt", "ExpiresAt")
                VALUES ({_a}, {Guid.NewGuid()}, 'X@EXAMPLE.COM', {_memberMembership}, 'A', {Now}, {Now.AddHours(1)})
                """));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }

        // Another workspace's owner bound to that workspace sees nothing of A.
        await using (var foreign = await db.Database.BeginTransactionAsync())
        {
            await DirectoryTransaction.BindWorkspaceAsync(db, _b, CancellationToken.None);
            await DirectoryTransaction.BindInvitationOwnerAsync(db, _b, _bOwnerMembership, CancellationToken.None);
            Assert.Empty(await db.Set<WorkspaceInvitation>().ToListAsync());
        }

        await using (var owner = await db.Database.BeginTransactionAsync())
        {
            await DirectoryTransaction.BindWorkspaceAsync(db, _a, CancellationToken.None);
            await DirectoryTransaction.BindInvitationOwnerAsync(db, _a, _ownerMembership, CancellationToken.None);
            Assert.Equal(id, await db.Set<WorkspaceInvitation>().Select(i => i.Id).SingleAsync());
            var denied = await Assert.ThrowsAsync<PostgresException>(() => db.Set<WorkspaceInvitation>()
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.WorkspaceName, "Changed")));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }

        await using (var wrong = await db.Database.BeginTransactionAsync())
        {
            await DirectoryTransaction.BindInvitationRedemptionAsync(db, _a, Guid.NewGuid(), CancellationToken.None);
            Assert.Empty(await db.Set<WorkspaceInvitation>().ToListAsync());
        }
        await using (var redemption = await db.Database.BeginTransactionAsync())
        {
            await DirectoryTransaction.BindInvitationRedemptionAsync(db, _a, id, CancellationToken.None);
            Assert.Equal(id, await db.Set<WorkspaceInvitation>().Select(i => i.Id).SingleAsync());
            var denied = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync($"""
                INSERT INTO auth."WorkspaceInvitations" ("TenantId", "Id", "NormalizedEmail", "InviterMembershipId",
                    "WorkspaceName", "CreatedAt", "ExpiresAt")
                VALUES ({_a}, {Guid.NewGuid()}, 'X@EXAMPLE.COM', {_ownerMembership}, 'A', {Now}, {Now.AddHours(1)})
                """));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }
        await using (var both = await db.Database.BeginTransactionAsync())
        {
            await DirectoryTransaction.BindWorkspaceAsync(db, _a, CancellationToken.None);
            await DirectoryTransaction.BindInvitationOwnerAsync(db, _a, _ownerMembership, CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DirectoryTransaction.BindInvitationOwnerAsync(db, _a, _ownerMembership, CancellationToken.None));
        }
    }

    [PostgresFact]
    public async Task BindWorkspace_StaleInvitationSettingOnPooledConnection_IsRefused()
    {
        await using var database = await SeedAsync();
        await IssueAsync(database);
        await using var db = Runtime(database, reuseScope: true, retry: false);
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlAsync($"SELECT set_config('app.invitation_owner', {_ownerMembership.ToString("D")}, false)");

        await using var transaction = await db.Database.BeginTransactionAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DirectoryTransaction.BindWorkspaceAsync(db, _a, CancellationToken.None));
    }

    [PostgresFact]
    public async Task Accept_WithRole_AddsOneNonOwnerMembershipWithThatRoleOnly()
    {
        await using var database = await SeedAsync();
        var id = await IssueAsync(database, _support);
        var outside = await OutsideAsync(database, _a);
        await using var db = Runtime(database, reuseScope: true);

        Assert.Equal(WorkspaceInvitationOutcome.Success, await AcceptAsync(db, id, _support));

        Assert.Equal(0, await db.Set<WorkspaceInvitation>().CountAsync());
        Assert.Equal(outside, await OutsideAsync(database, _a));
        await using var verify = Admin(database);
        var membership = await verify.Set<WorkspaceMembership>().AsNoTracking()
            .SingleAsync(m => m.TenantId == _a && m.UserId == _recipient);
        Assert.Equal((false, false, (Guid?)null), (membership.IsOwner, membership.IsSuspended, membership.OwnerApprovedAfterLockId));
        Assert.Equal(new[] { _support }, await verify.Set<WorkspaceRoleAssignment>()
            .Where(a => a.TenantId == _a && a.MembershipId == membership.Id).Select(a => a.RoleId).ToListAsync());
        Assert.False(await verify.Set<WorkspaceInvitation>().AnyAsync());
        var receipt = await verify.Set<WorkspaceAuditEvent>().SingleAsync(e => e.Action == WorkspaceInvitationService.AcceptedAction);
        Assert.Equal((_a, membership.Id, (Guid?)id), (receipt.TenantId, receipt.ActorMembershipId, receipt.TargetId));
        // Global account state is untouched.
        var account = await verify.Users.AsNoTracking().SingleAsync(u => u.Id == _recipient);
        Assert.Equal((RecipientStamp, true, RecipientEmail.ToUpperInvariant()),
            (account.SecurityStamp, account.EmailConfirmed, account.NormalizedEmail));

        var authority = await db.ReadWorkspaceAuthorityAsync(_recipient, TenantScope.ForTenant(_a));
        Assert.Equal((membership.Id, false), (authority?.MembershipId, authority?.IsOwner));
        Assert.Equal([AppPermissions.Roles.View], authority?.ToAccess().Permissions);
        Assert.Equal(WorkspaceInvitationOutcome.Missing, await AcceptAsync(db, id, _support));
    }

    [PostgresFact]
    public async Task Accept_WithoutRole_AddsARolelessMembership()
    {
        await using var database = await SeedAsync();
        var id = await IssueAsync(database);
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceInvitationOutcome.Success, await AcceptAsync(db, id));

        await using var verify = Admin(database);
        var membership = await verify.Set<WorkspaceMembership>().AsNoTracking()
            .SingleAsync(m => m.TenantId == _a && m.UserId == _recipient);
        Assert.False(await verify.Set<WorkspaceRoleAssignment>().AnyAsync(a => a.MembershipId == membership.Id));
        Assert.Empty(await Invitations(db, _recipient, _recipientSession, RecipientStamp).ListMineAsync());
    }

    [PostgresTheory]
    [InlineData(Rejection.OtherAccountsSession)]
    [InlineData(Rejection.ConsentOtherRole)]
    [InlineData(Rejection.ConsentNoRole)]
    [InlineData(Rejection.ConsentOtherWorkspace)]
    [InlineData(Rejection.UnknownInvitation)]
    [InlineData(Rejection.Revoked)]
    [InlineData(Rejection.Expired)]
    [InlineData(Rejection.EmailChanged)]
    [InlineData(Rejection.Unverified)]
    [InlineData(Rejection.PendingAdminInvitation)]
    [InlineData(Rejection.AdministrativeLock)]
    [InlineData(Rejection.LockIncidentAfterIssuance)]
    [InlineData(Rejection.SessionRevoked)]
    [InlineData(Rejection.StampRotated)]
    [InlineData(Rejection.SessionExpired)]
    [InlineData(Rejection.InviterDemoted)]
    [InlineData(Rejection.InviterSuspended)]
    [InlineData(Rejection.InviterLocked)]
    [InlineData(Rejection.InviterRemoved)]
    [InlineData(Rejection.WorkspaceSuspended)]
    [InlineData(Rejection.RoleGainedGrant)]
    [InlineData(Rejection.RoleRenamed)]
    [InlineData(Rejection.RoleReranked)]
    [InlineData(Rejection.AlreadyMember)]
    [InlineData(Rejection.SuspendedMember)]
    public async Task Accept_InvalidOrStale_IsMissingAndChangesNothing(Rejection rejection)
    {
        await using var database = await SeedAsync();
        var id = await IssueAsync(database, _support);
        var (invitationId, consent, accountId, sessionId, stamp) = await ArrangeRejectionAsync(database, rejection, id);
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database, reuseScope: true);

        Assert.Equal(WorkspaceInvitationOutcome.Missing,
            await Invitations(db, accountId, sessionId, stamp).AcceptAsync(invitationId, consent));

        Assert.Equal(0, await db.Set<Workspace>().CountAsync());
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Accept_AuditRejected_RollsBackEveryChange()
    {
        await using var database = await SeedAsync();
        var id = await IssueAsync(database, _support);
        await ExecuteAdminAsync(database, $"""
            ALTER TABLE audit."WorkspaceAuditEvents" ADD CHECK ("Action" <> '{WorkspaceInvitationService.AcceptedAction}')
            """);
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database);

        var error = await Assert.ThrowsAsync<PostgresException>(() => AcceptAsync(db, id, _support));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Accept_CommitFails_IsNeverRepeated()
    {
        await using var database = await SeedAsync();
        var id = await IssueAsync(database);
        var before = await SnapshotAsync(database);
        var commit = new FailCommit();
        await using var db = Runtime(database, commit: commit);

        var error = await Assert.ThrowsAsync<WorkspaceWriteOutcomeUnknownException>(() => AcceptAsync(db, id));

        Assert.IsType<PostgresException>(error.InnerException);
        Assert.Equal(1, commit.Commits);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Accept_ConcurrentAttempts_ExactlyOneSucceeds()
    {
        await using var database = await SeedAsync();
        var id = await IssueAsync(database, _support);
        await using var first = Runtime(database);
        await using var second = Runtime(database);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{_a}' FOR UPDATE""");

        var attempts = new[] { AcceptAsync(first, id, _support), AcceptAsync(second, id, _support) };
        await WaitUntilRuntimeBlocksAsync(database, waiters: 2);
        await blocker.CommitAsync();
        var outcomes = await Task.WhenAll(attempts).WaitAsync(Timeout);

        Assert.Equal(new[] { WorkspaceInvitationOutcome.Success, WorkspaceInvitationOutcome.Missing }.Order(), outcomes.Order());
        await using var verify = Admin(database);
        Assert.Equal(1, await verify.Set<WorkspaceMembership>().CountAsync(m => m.TenantId == _a && m.UserId == _recipient));
        Assert.Equal(1, await verify.Set<WorkspaceAuditEvent>().CountAsync(e => e.Action == WorkspaceInvitationService.AcceptedAction));
    }

    /// <summary>
    /// Each change holds a row lock one of the acceptance's locks conflicts with, so the acceptance is observed waiting
    /// before the change commits and must decide from the committed result.
    /// </summary>
    [PostgresTheory]
    [InlineData("email", "auth.\"Users\"")]
    [InlineData("session", "auth.\"Sessions\"")]
    [InlineData("revoke", "auth.\"WorkspaceInvitations\"")]
    [InlineData("demote", "auth.\"WorkspaceMemberships\"")]
    [InlineData("grant", "auth.\"WorkspaceRoles\"")]
    public async Task Accept_ChangeCommittedWhileWaiting_IsMissing(string change, string lockedTable)
    {
        await using var database = await SeedAsync();
        var id = await IssueAsync(database, _support);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync(change switch
        {
            "email" => $"""UPDATE auth."Users" SET "NormalizedEmail" = 'MOVED@EXAMPLE.COM' WHERE "Id" = '{_recipient}'""",
            "session" => $"""UPDATE auth."Sessions" SET "RevokedAt" = '{Now:O}' WHERE "Id" = '{_recipientSession}'""",
            "revoke" => $"""DELETE FROM auth."WorkspaceInvitations" WHERE "Id" = '{id}'""",
            "demote" => $"""UPDATE auth."WorkspaceMemberships" SET "Owner" = false WHERE "Id" = '{_ownerMembership}'""",
            "grant" => $"""
                SELECT 1 FROM auth."WorkspaceRoles" WHERE "Id" = '{_support}' FOR NO KEY UPDATE;
                INSERT INTO auth."WorkspaceRolePermissions" ("TenantId", "RoleId", "Permission")
                VALUES ('{_a}', '{_support}', '{AppPermissions.Assistant.Use}')
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        });

        await using var db = Runtime(database);
        var accept = AcceptAsync(db, id, _support);
        var waiting = await WaitUntilRuntimeBlocksAsync(database);
        Assert.False(accept.IsCompleted);
        Assert.Contains(lockedTable, waiting, StringComparison.Ordinal);
        await blocker.CommitAsync();

        Assert.Equal(WorkspaceInvitationOutcome.Missing, await accept.WaitAsync(Timeout));
        await using var verify = Admin(database);
        Assert.False(await verify.Set<WorkspaceMembership>().AnyAsync(m => m.TenantId == _a && m.UserId == _recipient));
        Assert.False(await verify.Set<WorkspaceAuditEvent>().AnyAsync(e => e.Action == WorkspaceInvitationService.AcceptedAction));
    }

    [PostgresFact]
    public async Task Accept_InvitationHeldPastTimeout_IsBusyAndRollsBack()
    {
        await using var database = await SeedAsync();
        var id = await IssueAsync(database);
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""SELECT 1 FROM auth."WorkspaceInvitations" WHERE "Id" = '{id}' FOR UPDATE""");

        Assert.Equal(WorkspaceInvitationOutcome.Busy, await AcceptAsync(db, id).WaitAsync(Timeout));

        await blocker.ExecuteAsync($"""
            SELECT 1 FROM auth."Users" WHERE "Id" = '{_recipient}' FOR UPDATE NOWAIT;
            SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{_a}' FOR UPDATE NOWAIT
            """);
        await blocker.CommitAsync();
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Deletion_Recipient_OnlyUnbindsSoTheOwnerSeesNoChange()
    {
        await using var database = await SeedAsync();
        var id = await IssueAsync(database);
        await using var db = Runtime(database);
        var listed = await Invitations(db).ListAsync(_a, _ownerMembership);

        // As account deletion runs it: the runtime login removes the account row, which is outside row security.
        Assert.Equal(1, await db.Users.Where(u => u.Id == _recipient).ExecuteDeleteAsync());

        Assert.Equal(listed.Invitations, (await Invitations(db).ListAsync(_a, _ownerMembership)).Invitations);
        Assert.Equal(WorkspaceInvitationOutcome.Duplicate,
            (await Invitations(db).IssueAsync(_a, _ownerMembership, RecipientEmail, null)).Outcome);
        await using var verify = Admin(database);
        var stored = await verify.Set<WorkspaceInvitation>().AsNoTracking().SingleAsync();
        Assert.Equal((id, (Guid?)null), (stored.Id, stored.RecipientUserId));
    }

    [PostgresFact]
    public async Task Deletion_Role_DiscardsItsPendingInvitationsAndKeepsTheReceipts()
    {
        await using var database = await SeedAsync();
        var roleless = await IssueAsync(database);
        Guid withRole;
        await using (var db = Runtime(database))
        {
            withRole = (await Invitations(db).IssueAsync(_a, _ownerMembership, "x@example.com", _support)).InvitationId!.Value;
        }

        await ExecuteAdminAsync(database, $"""DELETE FROM auth."WorkspaceRoles" WHERE "Id" = '{_support}'""");

        await using var verify = Admin(database);
        Assert.Equal(new[] { roleless }, await verify.Set<WorkspaceInvitation>().Select(i => i.Id).ToListAsync());
        Assert.Equal(new Guid?[] { roleless, withRole }.Order(), (await verify.Set<WorkspaceAuditEvent>()
            .Where(e => e.Action == WorkspaceInvitationService.IssuedAction).Select(e => e.TargetId).ToListAsync()).Order());
    }

    [PostgresFact]
    public async Task Issue_ConcurrentForOneAddress_OneSucceedsAndOneIsDuplicate()
    {
        await using var database = await SeedAsync();
        await using var first = Runtime(database);
        await using var second = Runtime(database);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{_a}' FOR UPDATE""");

        var attempts = new[]
        {
            Invitations(first).IssueAsync(_a, _ownerMembership, RecipientEmail, null),
            Invitations(second).IssueAsync(_a, _ownerMembership, RecipientEmail, null)
        };
        await WaitUntilRuntimeBlocksAsync(database, waiters: 2);
        await blocker.CommitAsync();
        var outcomes = await Task.WhenAll(attempts).WaitAsync(Timeout);

        Assert.Equal(new[] { WorkspaceInvitationOutcome.Success, WorkspaceInvitationOutcome.Duplicate }.Order(),
            outcomes.Select(o => o.Outcome).Order());
        await using var verify = Admin(database);
        Assert.Equal(1, await verify.Set<WorkspaceInvitation>().CountAsync());
        Assert.Equal(1, await verify.Set<WorkspaceAuditEvent>().CountAsync());
    }

    [PostgresFact]
    public async Task Remove_MemberHoldingAnInvitationToAnEarlierAddress_CannotRejoinThroughIt()
    {
        await using var database = await SeedAsync();
        // Bound while the account used its first address, which it later leaves and joins through a second invitation.
        var earlier = await IssueAsync(database);
        await SetRecipientEmailAsync(database, MovedEmail);
        await using var db = Runtime(database);
        var later = (await Invitations(db).IssueAsync(_a, _ownerMembership, MovedEmail, null)).InvitationId!.Value;
        Assert.Equal(WorkspaceInvitationOutcome.Success, await AcceptAsync(db, later));
        var membership = await RecipientMembershipAsync(database);
        var listed = await Invitations(db).ListAsync(_a, _ownerMembership);

        Assert.Equal(WorkspaceMemberOutcome.Success,
            await Members(db).RemoveAsync(_a, _ownerMembership, membership, new WorkspaceMemberState([], false)));

        // The owner sees exactly the same list and duplicate check, so nothing links the two addresses.
        Assert.Equal(listed.Invitations, (await Invitations(db).ListAsync(_a, _ownerMembership)).Invitations);
        Assert.Equal(WorkspaceInvitationOutcome.Duplicate,
            (await Invitations(db).IssueAsync(_a, _ownerMembership, RecipientEmail, null)).Outcome);
        await SetRecipientEmailAsync(database, RecipientEmail);
        Assert.Empty(await Invitations(db, _recipient, _recipientSession, RecipientStamp).ListMineAsync());
        Assert.Equal(WorkspaceInvitationOutcome.Missing, await AcceptAsync(db, earlier));
        await using var verify = Admin(database);
        var stored = await verify.Set<WorkspaceInvitation>().AsNoTracking().SingleAsync();
        Assert.Equal((earlier, (Guid?)null, (Guid?)null), (stored.Id, stored.RecipientUserId, stored.ExpectedRevocationId));
        Assert.False(await verify.Set<WorkspaceMembership>().AnyAsync(m => m.UserId == _recipient));
        // Only the removal receipt: no receipt names the unbound invitation.
        Assert.Equal(["workspace_member.removed"], await verify.Set<WorkspaceAuditEvent>()
            .Where(e => e.Action != WorkspaceInvitationService.IssuedAction && e.Action != WorkspaceInvitationService.AcceptedAction)
            .Select(e => e.Action).ToListAsync());
    }

    [PostgresFact]
    public async Task Remove_AfterOwnerAcceptanceAndDemotion_InvitationPredatingTheMembershipCannotReadmit()
    {
        await using var database = await SeedAsync();
        var id = await IssueAsync(database, _support);
        // As an accepted owner offer leaves it, then the ownership is revoked and the owner removes the account.
        var membership = Guid.NewGuid();
        await ExecuteAdminAsync(database, $"""
            INSERT INTO auth."WorkspaceMemberships" ("TenantId", "Id", "UserId", "Owner", "Suspended")
            VALUES ('{_a}', '{membership}', '{_recipient}', true, false)
            """);
        await using var db = Runtime(database);
        Assert.Equal(WorkspaceInvitationOutcome.Missing, await AcceptAsync(db, id, _support));
        Assert.Equal(WorkspaceMemberOutcome.Protected,
            await Members(db).RemoveAsync(_a, _ownerMembership, membership, new WorkspaceMemberState([], false)));
        await ExecuteAdminAsync(database, $"""UPDATE auth."WorkspaceMemberships" SET "Owner" = false WHERE "Id" = '{membership}'""");

        Assert.Equal(WorkspaceMemberOutcome.Success,
            await Members(db).RemoveAsync(_a, _ownerMembership, membership, new WorkspaceMemberState([], false)));

        Assert.Empty(await Invitations(db, _recipient, _recipientSession, RecipientStamp).ListMineAsync());
        Assert.Equal(WorkspaceInvitationOutcome.Missing, await AcceptAsync(db, id, _support));
        await using var verify = Admin(database);
        Assert.Null(await verify.Set<WorkspaceInvitation>().Select(i => i.RecipientUserId).SingleAsync());
    }

    [PostgresFact]
    public async Task Issue_SuspendedMember_StaysUnredeemableAfterRemoval()
    {
        await using var database = await SeedAsync();
        var membership = Guid.NewGuid();
        await ExecuteAdminAsync(database, $"""
            INSERT INTO auth."WorkspaceMemberships" ("TenantId", "Id", "UserId", "Owner", "Suspended")
            VALUES ('{_a}', '{membership}', '{_recipient}', false, true)
            """);
        var id = await IssueAsync(database);
        await using var verify = Admin(database);
        Assert.Null(await verify.Set<WorkspaceInvitation>().Select(i => i.RecipientUserId).SingleAsync());
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceMemberOutcome.Success,
            await Members(db).RemoveAsync(_a, _ownerMembership, membership, new WorkspaceMemberState([], true)));

        Assert.Empty(await Invitations(db, _recipient, _recipientSession, RecipientStamp).ListMineAsync());
        Assert.Equal(WorkspaceInvitationOutcome.Missing, await AcceptAsync(db, id));
    }

    [PostgresFact]
    public async Task Remove_MemberWithInvitationsAtSeveralAddresses_UnbindsOnlyThatAccountInThatWorkspace()
    {
        await using var database = await SeedAsync();
        var first = await IssueAsync(database, _support);
        await SetRecipientEmailAsync(database, MovedEmail);
        await using var db = Runtime(database);
        var second = (await Invitations(db).IssueAsync(_a, _ownerMembership, MovedEmail, null)).InvitationId!.Value;
        var others = (await Invitations(db).IssueAsync(_a, _ownerMembership, OtherEmail, null)).InvitationId!.Value;
        var elsewhere = (await Invitations(db, _other, _otherSession, OtherStamp, _bOwnerMembership, tenantId: _b)
            .IssueAsync(_b, _bOwnerMembership, MovedEmail, null)).InvitationId!.Value;
        var membership = Guid.NewGuid();
        await ExecuteAdminAsync(database, $"""
            INSERT INTO auth."WorkspaceMemberships" ("TenantId", "Id", "UserId", "Owner", "Suspended")
            VALUES ('{_a}', '{membership}', '{_recipient}', false, false)
            """);
        var listed = await Invitations(db).ListAsync(_a, _ownerMembership);
        await using var verify = Admin(database);
        var before = await verify.Set<WorkspaceInvitation>().AsNoTracking().OrderBy(i => i.Id).ToListAsync();

        Assert.Equal(WorkspaceMemberOutcome.Success,
            await Members(db).RemoveAsync(_a, _ownerMembership, membership, new WorkspaceMemberState([], false)));

        Assert.Equal(listed.Invitations, (await Invitations(db).ListAsync(_a, _ownerMembership)).Invitations);
        var after = await verify.Set<WorkspaceInvitation>().AsNoTracking().OrderBy(i => i.Id).ToListAsync();
        Assert.Equal(
            new[] { (first, (Guid?)null), (second, null), (others, _other), (elsewhere, _recipient) }.OrderBy(i => i.Item1),
            after.Select(i => (i.Id, i.RecipientUserId)));
        // Everything but the binding is kept as issued.
        Assert.Equal(
            before.Select(i => (i.TenantId, i.Id, i.NormalizedEmail, i.InviterMembershipId, i.WorkspaceName, i.RoleId,
                i.RoleName, i.RoleRank, string.Join(",", i.RolePermissions ?? []), i.CreatedAt, i.ExpiresAt)),
            after.Select(i => (i.TenantId, i.Id, i.NormalizedEmail, i.InviterMembershipId, i.WorkspaceName, i.RoleId,
                i.RoleName, i.RoleRank, string.Join(",", i.RolePermissions ?? []), i.CreatedAt, i.ExpiresAt)));
        Assert.Equal(WorkspaceInvitationOutcome.Missing, await AcceptAsync(db, second));
        Assert.Equal([elsewhere], (await Invitations(db, _recipient, _recipientSession, RecipientStamp).ListMineAsync())
            .Select(i => i.Id));
    }

    [PostgresFact]
    public async Task Remove_RestrictiveInvitationPolicy_RollsBackWithoutReceipt()
    {
        await using var database = await SeedAsync();
        await IssueAsync(database);
        var membership = Guid.NewGuid();
        await ExecuteAdminAsync(database, $"""
            INSERT INTO auth."WorkspaceMemberships" ("TenantId", "Id", "UserId", "Owner", "Suspended")
            VALUES ('{_a}', '{membership}', '{_recipient}', false, false);
            CREATE POLICY narrow ON auth."WorkspaceInvitations" AS RESTRICTIVE USING ("NormalizedEmail" <> '{OtherEmail.ToUpperInvariant()}');
            """);
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Members(db).RemoveAsync(_a, _ownerMembership, membership, new WorkspaceMemberState([], false)));

        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Remove_AuditRejected_KeepsTheMembershipAndEveryInvitationBinding()
    {
        await using var database = await SeedAsync();
        await IssueAsync(database);
        var membership = Guid.NewGuid();
        await ExecuteAdminAsync(database, $"""
            INSERT INTO auth."WorkspaceMemberships" ("TenantId", "Id", "UserId", "Owner", "Suspended")
            VALUES ('{_a}', '{membership}', '{_recipient}', false, false);
            ALTER TABLE audit."WorkspaceAuditEvents" ADD CHECK ("Action" <> 'workspace_member.removed');
            """);
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            Members(db).RemoveAsync(_a, _ownerMembership, membership, new WorkspaceMemberState([], false)));

        // The unbinding and the removal commit together or not at all.
        Assert.Equal(before, await SnapshotAsync(database));
        await using var verify = Admin(database);
        Assert.Equal(_recipient, await verify.Set<WorkspaceInvitation>().Select(i => i.RecipientUserId).SingleAsync());
    }

    [PostgresFact]
    public async Task Issue_InviterAccountLockedOrRevoked_StillDuplicateSoCoOwnersLearnNothing()
    {
        await using var database = await SeedAsync();
        await IssueAsync(database);
        await ExecuteAdminAsync(database,
            $"""UPDATE auth."WorkspaceMemberships" SET "Owner" = true WHERE "Id" = '{_memberMembership}'""");
        // Account state the member list does not show: a lock incident and an active administrative lock.
        var lockId = await RevokeOwnershipAsync(database, _owner);
        await ExecuteAdminAsync(database,
            $"""INSERT INTO auth."AdministrativeLocks" ("UserId", "LockId") VALUES ('{_owner}', '{lockId}')""");
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceInvitationOutcome.Duplicate, (await Invitations(db, _member, _memberSession, MemberStamp,
            _memberMembership).IssueAsync(_a, _memberMembership, RecipientEmail, null)).Outcome);

        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Issue_InviterNoLongerOwner_ReplacesTheUnusableInvitationWithAReceipt()
    {
        await using var database = await SeedAsync();
        var stale = await IssueAsync(database);
        await ExecuteAdminAsync(database, $"""
            UPDATE auth."WorkspaceMemberships" SET "Owner" = true WHERE "Id" = '{_memberMembership}';
            UPDATE auth."WorkspaceMemberships" SET "Owner" = false WHERE "Id" = '{_ownerMembership}';
            """);
        await using var db = Runtime(database);
        var owner = Invitations(db, _member, _memberSession, MemberStamp, _memberMembership);

        var issued = await owner.IssueAsync(_a, _memberMembership, RecipientEmail, null);

        Assert.Equal(WorkspaceInvitationOutcome.Success, issued.Outcome);
        await AssertReplacedAsync(database, stale, issued.InvitationId!.Value, _memberMembership);
        Assert.Equal(WorkspaceInvitationOutcome.Success, await AcceptAsync(db, issued.InvitationId!.Value));
    }

    [PostgresFact]
    public async Task Issue_RoleChangedSinceIssuance_ReplacesTheUnusableInvitationWithAReceipt()
    {
        await using var database = await SeedAsync();
        var stale = await IssueAsync(database, _support);
        await using var db = Runtime(database);
        // An unchanged role still blocks the address.
        Assert.Equal(WorkspaceInvitationOutcome.Duplicate,
            (await Invitations(db).IssueAsync(_a, _ownerMembership, RecipientEmail, _support)).Outcome);
        await ExecuteAdminAsync(database, $"""
            INSERT INTO auth."WorkspaceRolePermissions" ("TenantId", "RoleId", "Permission")
            VALUES ('{_a}', '{_support}', '{AppPermissions.Assistant.Use}')
            """);

        var issued = await Invitations(db).IssueAsync(_a, _ownerMembership, RecipientEmail, _support);

        Assert.Equal(WorkspaceInvitationOutcome.Success, issued.Outcome);
        await AssertReplacedAsync(database, stale, issued.InvitationId!.Value, _ownerMembership);
        Assert.Equal(WorkspaceInvitationOutcome.Success, await AcceptAsync(db, issued.InvitationId!.Value, _support));
    }

    [PostgresFact]
    public async Task Issue_VerifiedPlatformOperator_BindsAndAcceptsLikeAnyAccount()
    {
        await using var database = await SeedAsync();
        await using (var admin = Admin(database))
        {
            var role = TestRoles.Create("Operator");
            role.Scope = RoleScope.Platform;
            role.GrantsAllPermissions = true;
            admin.Roles.Add(role);
            admin.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _recipient, RoleId = role.Id });
            await admin.SaveChangesAsync();
        }

        var id = await IssueAsync(database, _support);
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceInvitationOutcome.Success, await AcceptAsync(db, id, _support));
        await using var verify = Admin(database);
        Assert.False(await verify.Set<WorkspaceMembership>()
            .AnyAsync(m => m.TenantId == _a && m.UserId == _recipient && (m.IsOwner || m.IsSuspended)));
        Assert.True(await verify.Set<WorkspaceMembership>().AnyAsync(m => m.TenantId == _a && m.UserId == _recipient));
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    private Task SetRecipientEmailAsync(PostgresRestrictedRoleDatabase database, string email) =>
        ExecuteAdminAsync(database, $"""
            UPDATE auth."Users" SET "Email" = '{email}', "NormalizedEmail" = '{email.ToUpperInvariant()}'
            WHERE "Id" = '{_recipient}'
            """);

    private async Task<Guid> RecipientMembershipAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var verify = Admin(database);
        return await verify.Set<WorkspaceMembership>().Where(m => m.TenantId == _a && m.UserId == _recipient)
            .Select(m => m.Id).SingleAsync();
    }

    /// <summary>The stale invitation is gone with an invalidation receipt by the issuing owner, and only the new one remains.</summary>
    private static async Task AssertReplacedAsync(PostgresRestrictedRoleDatabase database, Guid stale, Guid issued,
        Guid actor)
    {
        await using var verify = Admin(database);
        Assert.Equal([issued], await verify.Set<WorkspaceInvitation>().Select(i => i.Id).ToListAsync());
        var receipt = await verify.Set<WorkspaceAuditEvent>()
            .SingleAsync(e => e.Action == WorkspaceInvitationService.InvalidatedAction);
        Assert.Equal((actor, (Guid?)stale), (receipt.ActorMembershipId, receipt.TargetId));
    }

    private WorkspaceMemberService Members(MyProjectDbContext db)
    {
        var http = new DefaultHttpContext();
        http.Features.Set(new ValidatedSession(_owner, _ownerSession, HashHelper.Sha256(OwnerStamp)));
        var admission = new WorkspaceAdmission();
        admission.Bind(new WorkspaceAuthority(_a, "A", _owner, _ownerMembership, true, 0, FrozenSet<Guid>.Empty,
            FrozenSet<string>.Empty));
        return new WorkspaceMemberService(db, _clock, admission, new HttpContextAccessor { HttpContext = http });
    }

    private Task<WorkspaceInvitationOutcome> AcceptAsync(MyProjectDbContext db, Guid id, Guid? roleId = null) =>
        Invitations(db, _recipient, _recipientSession, RecipientStamp)
            .AcceptAsync(id, new WorkspaceInvitationConsent(_a, roleId));

    /// <summary>Issues an invitation to the recipient's address as A's owner, through the service.</summary>
    private async Task<Guid> IssueAsync(PostgresRestrictedRoleDatabase database, Guid? roleId = null)
    {
        await using var db = Runtime(database);
        var issued = await Invitations(db).IssueAsync(_a, _ownerMembership, RecipientEmail, roleId);
        Assert.Equal(WorkspaceInvitationOutcome.Success, issued.Outcome);
        return issued.InvitationId!.Value;
    }

    private async Task<(Guid Id, WorkspaceInvitationConsent Consent, Guid Account, Guid Session, string Stamp)>
        ArrangeRejectionAsync(PostgresRestrictedRoleDatabase database, Rejection rejection, Guid id)
    {
        var consent = new WorkspaceInvitationConsent(_a, _support);
        var recipient = (id, consent, _recipient, _recipientSession, RecipientStamp);
        switch (rejection)
        {
            case Rejection.OtherAccountsSession:
                return (id, consent, _other, _otherSession, OtherStamp);
            case Rejection.ConsentOtherRole:
                return (id, consent with { RoleId = Guid.NewGuid() }, _recipient, _recipientSession, RecipientStamp);
            case Rejection.ConsentNoRole:
                return (id, consent with { RoleId = null }, _recipient, _recipientSession, RecipientStamp);
            case Rejection.ConsentOtherWorkspace:
                return (id, consent with { TenantId = _b }, _recipient, _recipientSession, RecipientStamp);
            case Rejection.UnknownInvitation:
                return (Guid.NewGuid(), consent, _recipient, _recipientSession, RecipientStamp);
            case Rejection.Revoked:
                await ExecuteAdminAsync(database, $"""DELETE FROM auth."WorkspaceInvitations" WHERE "Id" = '{id}'""");
                return recipient;
            case Rejection.Expired:
                _clock.Advance(TimeSpan.FromHours(72)); // Exactly the exclusive deadline, inside the session's lifetime.
                return recipient;
            case Rejection.EmailChanged:
                await ExecuteAdminAsync(database, $"""
                    UPDATE auth."Users" SET "Email" = 'moved@example.com', "NormalizedEmail" = 'MOVED@EXAMPLE.COM'
                    WHERE "Id" = '{_recipient}'
                    """);
                return recipient;
            case Rejection.Unverified:
                await ExecuteAdminAsync(database, $"""UPDATE auth."Users" SET "EmailConfirmed" = false WHERE "Id" = '{_recipient}'""");
                return recipient;
            case Rejection.PendingAdminInvitation:
                await ExecuteAdminAsync(database, $"""UPDATE auth."Users" SET "InvitedAt" = '{Now:O}' WHERE "Id" = '{_recipient}'""");
                return recipient;
            case Rejection.AdministrativeLock:
            {
                var lockId = await RevokeOwnershipAsync(database, _recipient);
                await ExecuteAdminAsync(database,
                    $"""INSERT INTO auth."AdministrativeLocks" ("UserId", "LockId") VALUES ('{_recipient}', '{lockId}')""");
                return recipient;
            }
            case Rejection.LockIncidentAfterIssuance:
                // Unlocked again, but the incident still invalidates the earlier decision.
                await RevokeOwnershipAsync(database, _recipient);
                return recipient;
            case Rejection.SessionRevoked:
                await ExecuteAdminAsync(database,
                    $"""UPDATE auth."Sessions" SET "RevokedAt" = '{Now:O}' WHERE "Id" = '{_recipientSession}'""");
                return recipient;
            case Rejection.StampRotated:
                await ExecuteAdminAsync(database, $"""UPDATE auth."Users" SET "SecurityStamp" = 'rotated' WHERE "Id" = '{_recipient}'""");
                return recipient;
            case Rejection.SessionExpired:
                await ExecuteAdminAsync(database,
                    $"""UPDATE auth."Sessions" SET "ExpiresAt" = '{Now.AddHours(1):O}' WHERE "Id" = '{_recipientSession}'""");
                _clock.Advance(TimeSpan.FromHours(1));
                return recipient;
            case Rejection.InviterDemoted:
                // A second owner keeps the workspace open, so only the inviter's authority is gone.
                await ExecuteAdminAsync(database, $"""
                    UPDATE auth."WorkspaceMemberships" SET "Owner" = true WHERE "Id" = '{_memberMembership}';
                    UPDATE auth."WorkspaceMemberships" SET "Owner" = false WHERE "Id" = '{_ownerMembership}';
                    """);
                return recipient;
            case Rejection.InviterSuspended:
                await ExecuteAdminAsync(database, $"""
                    UPDATE auth."WorkspaceMemberships" SET "Owner" = true WHERE "Id" = '{_memberMembership}';
                    UPDATE auth."WorkspaceMemberships" SET "Suspended" = true WHERE "Id" = '{_ownerMembership}';
                    """);
                return recipient;
            case Rejection.InviterLocked:
            {
                await ExecuteAdminAsync(database,
                    $"""UPDATE auth."WorkspaceMemberships" SET "Owner" = true WHERE "Id" = '{_memberMembership}'""");
                var lockId = await RevokeOwnershipAsync(database, _owner);
                await ExecuteAdminAsync(database,
                    $"""INSERT INTO auth."AdministrativeLocks" ("UserId", "LockId") VALUES ('{_owner}', '{lockId}')""");
                return recipient;
            }
            case Rejection.InviterRemoved:
                // The invitation goes with the issuing membership.
                await ExecuteAdminAsync(database, $"""
                    UPDATE auth."WorkspaceMemberships" SET "Owner" = true WHERE "Id" = '{_memberMembership}';
                    DELETE FROM auth."WorkspaceMemberships" WHERE "Id" = '{_ownerMembership}';
                    """);
                return recipient;
            case Rejection.WorkspaceSuspended:
                await ExecuteAdminAsync(database, $"""UPDATE auth."Workspaces" SET "Status" = 'Suspended' WHERE "Id" = '{_a}'""");
                return recipient;
            case Rejection.RoleGainedGrant:
                await ExecuteAdminAsync(database, $"""
                    INSERT INTO auth."WorkspaceRolePermissions" ("TenantId", "RoleId", "Permission")
                    VALUES ('{_a}', '{_support}', '{AppPermissions.Assistant.Use}')
                    """);
                return recipient;
            case Rejection.RoleRenamed:
                await ExecuteAdminAsync(database,
                    $"""UPDATE auth."WorkspaceRoles" SET "Name" = 'Admin', "NormalizedName" = 'ADMIN' WHERE "Id" = '{_support}'""");
                return recipient;
            case Rejection.RoleReranked:
                await ExecuteAdminAsync(database, $"""UPDATE auth."WorkspaceRoles" SET "Rank" = 50 WHERE "Id" = '{_support}'""");
                return recipient;
            case Rejection.AlreadyMember:
                await ExecuteAdminAsync(database, $"""
                    INSERT INTO auth."WorkspaceMemberships" ("TenantId", "Id", "UserId", "Owner", "Suspended")
                    VALUES ('{_a}', '{Guid.NewGuid()}', '{_recipient}', false, false)
                    """);
                return recipient;
            case Rejection.SuspendedMember:
                await ExecuteAdminAsync(database, $"""
                    INSERT INTO auth."WorkspaceMemberships" ("TenantId", "Id", "UserId", "Owner", "Suspended")
                    VALUES ('{_a}', '{Guid.NewGuid()}', '{_recipient}', false, true)
                    """);
                return recipient;
            default:
                throw new ArgumentOutOfRangeException(nameof(rejection));
        }
    }

    private WorkspaceInvitationService Invitations(MyProjectDbContext db, Guid? userId = null, Guid? sessionId = null,
        string stamp = OwnerStamp, Guid? membershipId = null, bool isOwner = true, Guid? tenantId = null)
    {
        var account = userId ?? _owner;
        var http = new DefaultHttpContext();
        http.Features.Set(new ValidatedSession(account, sessionId ?? _ownerSession, HashHelper.Sha256(stamp)));
        var admission = new WorkspaceAdmission();
        admission.Bind(new WorkspaceAuthority(tenantId ?? _a, "A", account, membershipId ?? _ownerMembership, isOwner,
            0, FrozenSet<Guid>.Empty, FrozenSet<string>.Empty));
        var user = Substitute.For<IUserContext>();
        user.AuthenticatedUserId.Returns(account);
        return new WorkspaceInvitationService(db, user, _clock, admission, new HttpContextAccessor { HttpContext = http },
            new UpperInvariantLookupNormalizer());
    }

    /// <summary>
    /// A: the owner, a plain member and the Support role (roles.view). B: owned by another account, with its own role.
    /// The recipient and an unverified account belong to no workspace.
    /// </summary>
    private async Task<PostgresRestrictedRoleDatabase> SeedAsync()
    {
        var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        try
        {
            await using var db = Admin(database);
            db.AddRange(
                Account(_owner, OwnerEmail, OwnerStamp),
                Account(_member, "member@example.com", MemberStamp),
                Account(_recipient, RecipientEmail, RecipientStamp),
                Account(_other, OtherEmail, OtherStamp),
                new ApplicationUser
                {
                    Id = _unverified,
                    UserName = "unverified",
                    Email = UnverifiedEmail,
                    NormalizedEmail = UnverifiedEmail.ToUpperInvariant(),
                    SecurityStamp = "x"
                },
                Session(_ownerSession, _owner),
                Session(_memberSession, _member),
                Session(_recipientSession, _recipient),
                Session(_otherSession, _other),
                new WorkspaceInstallation { DefaultWorkspaceId = _a, Multiple = true },
                new Workspace { Id = _a, Name = "A", Status = WorkspaceStatus.Active },
                new Workspace { Id = _b, Name = "B", Status = WorkspaceStatus.Active },
                new WorkspaceMembership { TenantId = _a, Id = _ownerMembership, UserId = _owner, IsOwner = true },
                new WorkspaceMembership { TenantId = _a, Id = _memberMembership, UserId = _member },
                new WorkspaceMembership { TenantId = _b, Id = _bOwnerMembership, UserId = _other, IsOwner = true },
                new WorkspaceRole { TenantId = _a, Id = _support, Name = "Support", NormalizedName = "SUPPORT", Rank = 0 },
                new WorkspaceRole { TenantId = _b, Id = _foreign, Name = "Foreign", NormalizedName = "FOREIGN", Rank = 0 },
                new WorkspaceRolePermission { TenantId = _a, RoleId = _support, Permission = AppPermissions.Roles.View },
                new WorkspaceRolePermission { TenantId = _b, RoleId = _foreign, Permission = AppPermissions.Assistant.Use });
            await db.SaveChangesAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private static ApplicationUser Account(Guid id, string email, string stamp) => new()
    {
        Id = id,
        UserName = email,
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        EmailConfirmed = true,
        SecurityStamp = stamp
    };

    private UserSession Session(Guid id, Guid userId) => new()
    {
        Id = id,
        UserId = userId,
        CreatedAt = Now,
        ExpiresAt = Now.AddDays(7),
        IsPersistent = false
    };

    /// <summary>Records a new latest ownership revocation for the account and returns its receipt.</summary>
    private async Task<Guid> RevokeOwnershipAsync(PostgresRestrictedRoleDatabase database, Guid userId)
    {
        var lockId = Guid.NewGuid();
        await ExecuteAdminAsync(database, $"""
            INSERT INTO audit."AuditEvents" ("Id", "Action", "CreatedAt") VALUES ('{lockId}', 'AdminLockUser', '{Now:O}');
            INSERT INTO auth."OwnershipRevocations" ("UserId", "LockId") VALUES ('{userId}', '{lockId}')
            ON CONFLICT ("UserId") DO UPDATE SET "LockId" = EXCLUDED."LockId"
            """);
        return lockId;
    }

    private static async Task ExecuteAdminAsync(PostgresRestrictedRoleDatabase database, string sql)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The snapshot rows of every other workspace and of every account's global state.</summary>
    private static async Task<string[]> OutsideAsync(PostgresRestrictedRoleDatabase database, Guid tenantId) =>
        (await SnapshotAsync(database)).Where(row => !row.Contains(tenantId.ToString(), StringComparison.Ordinal)).ToArray();

    /// <summary>Every row an invitation operation may change, read past row security.</summary>
    private static async Task<string[]> SnapshotAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var db = Admin(database);
        var users = await db.Users.AsNoTracking().ToListAsync();
        var memberships = await db.Set<WorkspaceMembership>().AsNoTracking().ToListAsync();
        var assignments = await db.Set<WorkspaceRoleAssignment>().AsNoTracking().ToListAsync();
        var invitations = await db.Set<WorkspaceInvitation>().AsNoTracking().ToListAsync();
        var receipts = await db.Set<WorkspaceAuditEvent>().AsNoTracking().ToListAsync();
        var global = await db.Set<AuditEvent>().AsNoTracking().CountAsync();
        return users.Select(u => $"u:{u.Id}/{u.NormalizedEmail}/{u.EmailConfirmed}/{u.SecurityStamp}/{u.LockoutEnd}")
            .Concat(memberships.Select(m => $"m:{m.TenantId}/{m.Id}/{m.UserId}/{m.IsOwner}/{m.IsSuspended}/{m.OwnerApprovedAfterLockId}"))
            .Concat(assignments.Select(a => $"a:{a.TenantId}/{a.MembershipId}/{a.RoleId}"))
            .Concat(invitations.Select(i => $"i:{i.TenantId}/{i.Id}/{i.RecipientUserId}"))
            .Concat(receipts.Select(r => $"r:{r.TenantId}/{r.Id}/{r.Action}"))
            .Append($"g:{global}")
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    // The superuser connection bypasses row security, for seeding and for reading committed state.
    private static MyProjectDbContext Admin(PostgresRestrictedRoleDatabase database) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(database.AdminConnectionString).Options);

    // Retrying like production unless a test opens its own transactions, each on its own single-connection pool.
    private static MyProjectDbContext Runtime(PostgresRestrictedRoleDatabase database, bool reuseScope = false,
        IInterceptor? commit = null, bool retry = true)
    {
        var runtime = database.CreateRuntimeDataSource(o => o.NoResetOnClose = reuseScope);
        var options = new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(runtime, npgsql =>
            {
                if (retry)
                {
                    npgsql.EnableRetryOnFailure();
                }
            });
        if (commit is not null)
        {
            options.AddInterceptors(commit);
        }
        return new MyProjectDbContext(options.Options);
    }

    /// <summary>Waits until the given number of runtime backends wait on a lock and returns one waiting statement.</summary>
    private static async Task<string> WaitUntilRuntimeBlocksAsync(PostgresRestrictedRoleDatabase database, int waiters = 1)
    {
        await using var probe = new NpgsqlConnection(database.AdminConnectionString);
        await probe.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT query FROM pg_stat_activity
            WHERE datname = current_database() AND usename = @runtime AND wait_event_type = 'Lock'
            """, probe);
        command.Parameters.AddWithValue("runtime", database.RuntimeRole);
        for (var attempt = 0; attempt < 400; attempt++)
        {
            var queries = new List<string>();
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    queries.Add(reader.GetString(0));
                }
            }

            if (queries.Count >= waiters)
            {
                return queries[0];
            }

            await Task.Delay(25);
        }

        Assert.Fail("The acceptance never waited for the held lock.");
        return "";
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

    /// <summary>
    /// Lets the first commit (the read-only inbox lookup) through, then fails every commit as transient before it
    /// reaches the server, so the acceptance commits nothing.
    /// </summary>
    private sealed class FailCommit : DbTransactionInterceptor
    {
        private bool _inboxRead;

        public int Commits { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (!_inboxRead)
            {
                _inboxRead = true;
                return ValueTask.FromResult(result);
            }

            Commits++;
            throw new PostgresException("Connection lost during commit", "ERROR", "ERROR",
                PostgresErrorCodes.SerializationFailure);
        }
    }
}
