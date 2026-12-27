using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Tenancy;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// Owner nomination redemption, run by the restricted runtime login against the forced row security artifacts. Every
/// attempt locks the nominee's account and session, the workspace, the exact offer and the owner memberships, then
/// decides from state read after the last wait. Every rejection is <see cref="WorkspaceWriteOutcome.Missing"/> and
/// changes nothing.
/// </summary>
public sealed class WorkspaceOwnerAcceptancePostgresTests
{
    private const string NomineeStamp = "nominee-stamp";
    private const string OtherStamp = "other-stamp";
    private const string OldOwnerStamp = "old-owner-stamp";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly Guid _nominee = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();
    private readonly Guid _oldOwner = Guid.NewGuid();
    private readonly Guid _nomineeSession = Guid.NewGuid();
    private readonly Guid _otherSession = Guid.NewGuid();
    private readonly Guid _oldOwnerSession = Guid.NewGuid();
    private readonly Guid _pending = Guid.NewGuid();
    private readonly Guid _recovery = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _oldOwnerMembership = Guid.NewGuid();
    private readonly Guid _otherMembership = Guid.NewGuid();

    public enum Rejection
    {
        WrongRecipient,
        OtherAccountsSession,
        WrongWorkspace,
        UnknownOffer,
        Expired,
        ChangedReceipt,
        SupersededReceipt,
        ExpectedReceiptAbsent,
        SessionRevoked,
        StampRotated,
        SessionExpired,
        AdministrativeLock,
        Unverified,
        Invited,
        FirstOwnerOnActiveWorkspace,
        RecoveryOnPendingWorkspace,
        RecoverableOwnerExists,
        SuspendedNomineeMembership
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Accept_PromotionToOperatorOrSwitchToSingleWorkspace_InvalidatesNomination(bool promotion)
    {
        await using var database = await SeedAsync();
        var offerId = await OfferAsync(database, _pending, _nominee, OwnerOfferKind.FirstOwner);
        await using var admin = Admin(database);
        if (promotion)
        {
            TestRoles.AddOperatorRole(admin, _nominee);
        }
        else
        {
            admin.Add(new WorkspaceInstallation { DefaultWorkspaceId = _recovery, Multiple = false });
        }
        await admin.SaveChangesAsync();
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database);
        Assert.Equal(WorkspaceWriteOutcome.Missing, await AcceptAsync(db, _pending, offerId));
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Accept_FirstOwnerOfPendingWorkspace_ActivatesAndInsertsTheOwnerInOneTransaction()
    {
        await using var database = await SeedAsync();
        var offerId = await OfferAsync(database, _pending, _nominee, OwnerOfferKind.FirstOwner);
        await using var db = Runtime(database, reuseScope: true);

        Assert.Equal(WorkspaceWriteOutcome.Success, await AcceptAsync(db, _pending, offerId));

        // The scope ended with the transaction, also on the reused connection.
        Assert.Equal(0, await db.Set<Workspace>().CountAsync());
        await using var verify = Admin(database);
        Assert.Equal(WorkspaceStatus.Active, (await verify.Set<Workspace>().SingleAsync(w => w.Id == _pending)).Status);
        var owner = await verify.Set<WorkspaceMembership>().AsNoTracking().SingleAsync(m => m.TenantId == _pending);
        Assert.Equal((_nominee, true, false, (Guid?)null),
            (owner.UserId, owner.IsOwner, owner.IsSuspended, owner.OwnerApprovedAfterLockId));
        Assert.False(await verify.Set<WorkspaceOwnerOffer>().AnyAsync(o => o.TenantId == _pending));
        var receipt = await verify.Set<WorkspaceAuditEvent>().SingleAsync(e => e.TenantId == _pending);
        Assert.Equal((offerId, owner.Id, WorkspaceOwnerAcceptance.AcceptedAction),
            (receipt.Id, receipt.ActorMembershipId, receipt.Action));
        Assert.Equal(new[] { owner.Id }, await RecoverableOwnersAsync(verify, _pending));

        await using var reader = Runtime(database);
        var authority = await reader.ReadWorkspaceAuthorityAsync(_nominee, TenantScope.ForTenant(_pending));
        Assert.Equal((owner.Id, true), (authority?.MembershipId, authority?.IsOwner));
    }

    [PostgresFact]
    public async Task Accept_RecoveryByMember_PromotesThatMembershipAndDemotesAndSuspendsStaleOwners()
    {
        await using var database = await SeedAsync();
        var nomineeMembership = Guid.NewGuid();
        await ExecuteAdminAsync(database, $"""
            INSERT INTO auth."WorkspaceMemberships" ("TenantId", "Id", "UserId", "Owner", "Suspended")
            VALUES ('{_recovery}', '{nomineeMembership}', '{_nominee}', false, false)
            """);
        var offerId = await OfferAsync(database, _recovery, _nominee, OwnerOfferKind.Recovery);
        var outside = await OutsideAsync(database, _recovery);
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceWriteOutcome.Success, await AcceptAsync(db, _recovery, offerId));

        Assert.Equal(outside, await OutsideAsync(database, _recovery));
        await using var verify = Admin(database);
        Assert.Equal(
            new[]
            {
                (nomineeMembership, true, false, (Guid?)null),
                (_oldOwnerMembership, false, true, null),
                (_otherMembership, false, false, null)
            }.OrderBy(m => m.Item1),
            await MembershipsAsync(verify, _recovery));
        Assert.Equal(WorkspaceStatus.Active, (await verify.Set<Workspace>().SingleAsync(w => w.Id == _recovery)).Status);
        Assert.Equal(new[] { nomineeMembership }, await RecoverableOwnersAsync(verify, _recovery));
        var removed = await verify.Set<WorkspaceAuditEvent>().SingleAsync(e => e.Action == "workspace.owner_replaced");
        Assert.Equal(_oldOwnerMembership, removed.TargetId);
        Assert.Equal(nomineeMembership, removed.ActorMembershipId);
        var receipt = await verify.Set<WorkspaceAuditEvent>().SingleAsync(e => e.Action == WorkspaceOwnerAcceptance.AcceptedAction);
        Assert.Equal((_recovery, offerId, nomineeMembership), (receipt.TenantId, receipt.Id, receipt.ActorMembershipId));
    }

    [PostgresFact]
    public async Task Accept_PolicyDriftHidesRecoverableOwner_RefusesBeforeConsumption()
    {
        await using var database = await SeedAsync();
        var offerId = await OfferAsync(database, _recovery, _nominee, OwnerOfferKind.Recovery);
        await ExecuteAdminAsync(database, $"""
            DELETE FROM auth."OwnershipRevocations" WHERE "UserId" = '{_oldOwner}';
            CREATE POLICY hidden_owner ON auth."WorkspaceMemberships" AS RESTRICTIVE USING (NOT "Owner");
            """);
        await using var db = Runtime(database);
        await Assert.ThrowsAsync<InvalidOperationException>(() => AcceptAsync(db, _recovery, offerId));
        await using var verify = Admin(database);
        Assert.True(await verify.Set<WorkspaceOwnerOffer>().AnyAsync(o => o.Id == offerId));
        Assert.Equal(new[] { _oldOwnerMembership }, await RecoverableOwnersAsync(verify, _recovery));
        Assert.False(await verify.Set<WorkspaceAuditEvent>().AnyAsync());
    }

    [PostgresFact]
    public async Task Accept_RecoveryOfSuspendedWorkspace_KeepsTheWorkspaceSuspended()
    {
        await using var database = await SeedAsync();
        await ExecuteAdminAsync(database,
            $"""UPDATE auth."Workspaces" SET "Status" = 'Suspended' WHERE "Id" = '{_recovery}'""");
        var offerId = await OfferAsync(database, _recovery, _nominee, OwnerOfferKind.Recovery);
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceWriteOutcome.Success, await AcceptAsync(db, _recovery, offerId));

        await using var verify = Admin(database);
        Assert.Equal(WorkspaceStatus.Suspended, (await verify.Set<Workspace>().SingleAsync(w => w.Id == _recovery)).Status);
        var owner = await verify.Set<WorkspaceMembership>().AsNoTracking()
            .SingleAsync(m => m.TenantId == _recovery && m.UserId == _nominee);
        Assert.True(owner is { IsOwner: true, IsSuspended: false });
        Assert.Equal(new[] { owner.Id }, await RecoverableOwnersAsync(verify, _recovery));
    }

    [PostgresFact]
    public async Task Accept_StaleOwnerWithFreshNomination_KeepsItsMembershipAndRecordsTheCurrentReceipt()
    {
        await using var database = await SeedAsync();
        var revocation = await RevokeAsync(database, _oldOwner);
        var offerId = await OfferAsync(database, _recovery, _oldOwner, OwnerOfferKind.Recovery, revocation);
        var outside = await OutsideAsync(database, _recovery);
        await using var db = Runtime(database);

        var session = new ValidatedSession(_oldOwner, _oldOwnerSession, HashHelper.Sha256(OldOwnerStamp));
        Assert.Equal(WorkspaceWriteOutcome.Success,
            await db.AcceptOwnerOfferAsync(_recovery, offerId, session, _clock, CancellationToken.None));

        // The approval is per membership: the stale ownership of B is not restored.
        Assert.Equal(outside, await OutsideAsync(database, _recovery));
        await using var verify = Admin(database);
        Assert.Equal(
            new[] { (_oldOwnerMembership, true, false, (Guid?)revocation), (_otherMembership, false, false, null) }
                .OrderBy(m => m.Item1),
            await MembershipsAsync(verify, _recovery));
        Assert.Equal(new[] { _oldOwnerMembership }, await RecoverableOwnersAsync(verify, _recovery));
    }

    [PostgresFact]
    public async Task Accept_StaleOwnerWithoutFreshNomination_CannotRestoreItsOwnership()
    {
        await using var database = await SeedAsync();
        // The nomination predates the latest revocation, so it no longer reflects the operator's decision.
        var offerId = await OfferAsync(database, _recovery, _oldOwner, OwnerOfferKind.Recovery);
        await RevokeAsync(database, _oldOwner);
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database);

        var session = new ValidatedSession(_oldOwner, _oldOwnerSession, HashHelper.Sha256(OldOwnerStamp));
        Assert.Equal(WorkspaceWriteOutcome.Missing,
            await db.AcceptOwnerOfferAsync(_recovery, offerId, session, _clock, CancellationToken.None));
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresTheory]
    [InlineData(Rejection.WrongRecipient)]
    [InlineData(Rejection.OtherAccountsSession)]
    [InlineData(Rejection.WrongWorkspace)]
    [InlineData(Rejection.UnknownOffer)]
    [InlineData(Rejection.Expired)]
    [InlineData(Rejection.ChangedReceipt)]
    [InlineData(Rejection.SupersededReceipt)]
    [InlineData(Rejection.ExpectedReceiptAbsent)]
    [InlineData(Rejection.SessionRevoked)]
    [InlineData(Rejection.StampRotated)]
    [InlineData(Rejection.SessionExpired)]
    [InlineData(Rejection.AdministrativeLock)]
    [InlineData(Rejection.Unverified)]
    [InlineData(Rejection.Invited)]
    [InlineData(Rejection.FirstOwnerOnActiveWorkspace)]
    [InlineData(Rejection.RecoveryOnPendingWorkspace)]
    [InlineData(Rejection.RecoverableOwnerExists)]
    [InlineData(Rejection.SuspendedNomineeMembership)]
    public async Task Accept_InvalidOrStale_IsMissingAndChangesNothing(Rejection rejection)
    {
        await using var database = await SeedAsync();
        var (tenantId, offerId, session) = await ArrangeRejectionAsync(database, rejection);
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database, reuseScope: true);

        Assert.Equal(WorkspaceWriteOutcome.Missing,
            await db.AcceptOwnerOfferAsync(tenantId, offerId, session, _clock, CancellationToken.None));

        Assert.Equal(0, await db.Set<Workspace>().CountAsync());
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Accept_NewMembershipOfPreviouslyRevokedNominee_CarriesTheAcknowledgedReceipt()
    {
        await using var database = await SeedAsync();
        var revocation = await RevokeAsync(database, _nominee);
        var offerId = await OfferAsync(database, _recovery, _nominee, OwnerOfferKind.Recovery, revocation);
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceWriteOutcome.Success, await AcceptAsync(db, _recovery, offerId));

        await using var verify = Admin(database);
        var owner = await verify.Set<WorkspaceMembership>().AsNoTracking()
            .SingleAsync(m => m.TenantId == _recovery && m.UserId == _nominee);
        Assert.Equal((true, false, (Guid?)revocation), (owner.IsOwner, owner.IsSuspended, owner.OwnerApprovedAfterLockId));
        Assert.Equal(new[] { owner.Id }, await RecoverableOwnersAsync(verify, _recovery));
    }

    [PostgresFact]
    public async Task Accept_CommitFails_IsNeverRepeated()
    {
        await using var database = await SeedAsync();
        var offerId = await OfferAsync(database, _recovery, _nominee, OwnerOfferKind.Recovery);
        var before = await SnapshotAsync(database);
        var commit = new FailCommit();
        await using var db = Runtime(database, commit: commit);

        var error = await Assert.ThrowsAsync<WorkspaceWriteOutcomeUnknownException>(() => AcceptAsync(db, _recovery, offerId));

        Assert.IsType<PostgresException>(error.InnerException);
        Assert.Equal(1, commit.Commits);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Accept_EmptyIdentifiers_AreMissingWithoutTouchingTheDatabase()
    {
        await using var database = await SeedAsync();
        var offerId = await OfferAsync(database, _pending, _nominee, OwnerOfferKind.FirstOwner);
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceWriteOutcome.Missing, await AcceptAsync(db, Guid.Empty, offerId));
        Assert.Equal(WorkspaceWriteOutcome.Missing, await AcceptAsync(db, _pending, Guid.Empty));
        Assert.Equal(WorkspaceWriteOutcome.Missing, await db.AcceptOwnerOfferAsync(_pending, offerId,
            new ValidatedSession(_nominee, Guid.Empty, HashHelper.Sha256(NomineeStamp)), _clock, CancellationToken.None));
        await using var verify = Admin(database);
        Assert.True(await verify.Set<WorkspaceOwnerOffer>().AnyAsync(o => o.Id == offerId));
    }

    [PostgresFact]
    public async Task Accept_AuditRejected_RollsBackEveryChange()
    {
        await using var database = await SeedAsync();
        var offerId = await OfferAsync(database, _recovery, _nominee, OwnerOfferKind.Recovery);
        await ExecuteAdminAsync(database, $"""
            ALTER TABLE audit."WorkspaceAuditEvents" ADD CHECK ("Action" <> '{WorkspaceOwnerAcceptance.AcceptedAction}')
            """);
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database, reuseScope: true);

        var error = await Assert.ThrowsAsync<PostgresException>(() => AcceptAsync(db, _recovery, offerId));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(0, await db.Set<Workspace>().CountAsync());
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Accept_ConcurrentAttempts_ExactlyOneSucceeds()
    {
        await using var database = await SeedAsync();
        var offerId = await OfferAsync(database, _recovery, _nominee, OwnerOfferKind.Recovery);
        await using var first = Runtime(database);
        await using var second = Runtime(database);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{_recovery}' FOR UPDATE""");

        var attempts = new[] { AcceptAsync(first, _recovery, offerId), AcceptAsync(second, _recovery, offerId) };
        await WaitUntilRuntimeBlocksAsync(database, waiters: 2);
        await blocker.CommitAsync();
        var outcomes = await Task.WhenAll(attempts).WaitAsync(Timeout);

        Assert.Equal(new[] { WorkspaceWriteOutcome.Success, WorkspaceWriteOutcome.Missing }.Order(), outcomes.Order());
        await using var verify = Admin(database);
        Assert.Equal(1, await verify.Set<WorkspaceAuditEvent>().CountAsync(e => e.Action == WorkspaceOwnerAcceptance.AcceptedAction));
        Assert.Equal(1, await verify.Set<WorkspaceAuditEvent>().CountAsync(e => e.TargetId == _oldOwnerMembership));
        Assert.Single(await RecoverableOwnersAsync(verify, _recovery));
        Assert.Equal(1, await verify.Set<WorkspaceMembership>()
            .CountAsync(m => m.TenantId == _recovery && m.UserId == _nominee));
    }

    /// <summary>
    /// Each change holds a row lock one of the acceptance's locks conflicts with, so the acceptance is observed waiting
    /// before the change commits and must decide from the committed result.
    /// </summary>
    [PostgresTheory]
    [InlineData("receipt", "auth.\"Users\"", "FOR NO KEY UPDATE")]
    [InlineData("stamp", "auth.\"Users\"", "FOR NO KEY UPDATE")]
    [InlineData("session", "auth.\"Sessions\"", "FOR SHARE")]
    [InlineData("cancel", "auth.\"WorkspaceOwnerOffers\"", "FOR UPDATE")]
    [InlineData("owner", "auth.\"WorkspaceMemberships\"", "FOR UPDATE")]
    public async Task Accept_ChangeCommittedWhileWaiting_IsMissing(string change, string lockedTable, string lockMode)
    {
        await using var database = await SeedAsync();
        var offerId = await OfferAsync(database, _recovery, _nominee, OwnerOfferKind.Recovery);
        var lockId = Guid.NewGuid();
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync(change switch
        {
            // An administrative lock takes the account row first, as account administration does.
            "receipt" => $"""
                SELECT 1 FROM auth."Users" WHERE "Id" = '{_nominee}' FOR UPDATE;
                INSERT INTO audit."AuditEvents" ("Id", "Action", "CreatedAt") VALUES ('{lockId}', 'AdminLockUser', '{Now:O}');
                INSERT INTO auth."OwnershipRevocations" ("UserId", "LockId") VALUES ('{_nominee}', '{lockId}');
                """,
            "stamp" => $"""UPDATE auth."Users" SET "SecurityStamp" = 'rotated' WHERE "Id" = '{_nominee}'""",
            "session" => $"""UPDATE auth."Sessions" SET "RevokedAt" = '{Now:O}' WHERE "Id" = '{_nomineeSession}'""",
            "cancel" => $"""DELETE FROM auth."WorkspaceOwnerOffers" WHERE "TenantId" = '{_recovery}'""",
            // The stale owner regains a current approval, so the workspace no longer needs recovery.
            "owner" => $"""
                DELETE FROM auth."OwnershipRevocations" WHERE "UserId" = '{_oldOwner}';
                SELECT 1 FROM auth."WorkspaceMemberships" WHERE "TenantId" = '{_recovery}' AND "Id" = '{_oldOwnerMembership}'
                FOR UPDATE
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        });

        await using var db = Runtime(database);
        var accept = AcceptAsync(db, _recovery, offerId);
        var waiting = await WaitUntilRuntimeBlocksAsync(database);
        Assert.False(accept.IsCompleted);
        Assert.Contains(lockedTable, waiting, StringComparison.Ordinal);
        Assert.EndsWith(lockMode, waiting.TrimEnd(), StringComparison.Ordinal);
        await blocker.CommitAsync();

        Assert.Equal(WorkspaceWriteOutcome.Missing, await accept.WaitAsync(Timeout));
        await using var verify = Admin(database);
        Assert.False(await verify.Set<WorkspaceAuditEvent>().AnyAsync());
        Assert.False(await verify.Set<WorkspaceMembership>().AnyAsync(m => m.TenantId == _recovery && m.UserId == _nominee));
    }

    [PostgresFact]
    public async Task Accept_OfferHeldPastTimeout_IsBusyAndRollsBack()
    {
        await using var database = await SeedAsync();
        var offerId = await OfferAsync(database, _recovery, _nominee, OwnerOfferKind.Recovery);
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database, reuseScope: true);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync(
            $"""SELECT 1 FROM auth."WorkspaceOwnerOffers" WHERE "TenantId" = '{_recovery}' FOR UPDATE""");

        var watch = Stopwatch.StartNew();
        Assert.Equal(WorkspaceWriteOutcome.Busy, await AcceptAsync(db, _recovery, offerId).WaitAsync(Timeout));
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(WorkspaceWriteTransaction.LockTimeoutMilliseconds - 100),
            TimeSpan.FromMilliseconds(WorkspaceWriteTransaction.LockTimeoutMilliseconds * 2 - 500));

        // The account, session and workspace locks taken before the wait were released by the rollback.
        await blocker.ExecuteAsync($"""
            SELECT 1 FROM auth."Users" WHERE "Id" = '{_nominee}' FOR UPDATE NOWAIT;
            SELECT 1 FROM auth."Sessions" WHERE "Id" = '{_nomineeSession}' FOR UPDATE NOWAIT;
            SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{_recovery}' FOR UPDATE NOWAIT
            """);
        await blocker.CommitAsync();
        Assert.Equal(0, await db.Set<Workspace>().CountAsync());
        Assert.Equal(before, await SnapshotAsync(database));
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    private Task<WorkspaceWriteOutcome> AcceptAsync(MyProjectDbContext db, Guid tenantId, Guid offerId) =>
        db.AcceptOwnerOfferAsync(tenantId, offerId,
            new ValidatedSession(_nominee, _nomineeSession, HashHelper.Sha256(NomineeStamp)), _clock,
            CancellationToken.None);

    private async Task<(Guid TenantId, Guid OfferId, ValidatedSession Session)> ArrangeRejectionAsync(
        PostgresRestrictedRoleDatabase database, Rejection rejection)
    {
        var session = new ValidatedSession(_nominee, _nomineeSession, HashHelper.Sha256(NomineeStamp));
        Task<Guid> Recovery(Guid? expected = null) =>
            OfferAsync(database, _recovery, _nominee, OwnerOfferKind.Recovery, expected);

        switch (rejection)
        {
            case Rejection.WrongRecipient:
                return (_recovery, await OfferAsync(database, _recovery, _other, OwnerOfferKind.Recovery), session);
            case Rejection.OtherAccountsSession:
                return (_recovery, await Recovery(),
                    new ValidatedSession(_other, _otherSession, HashHelper.Sha256(OtherStamp)));
            case Rejection.WrongWorkspace:
                return (_b, await Recovery(), session);
            case Rejection.UnknownOffer:
                await Recovery();
                return (_recovery, Guid.NewGuid(), session);
            case Rejection.Expired:
            {
                var offerId = await Recovery();
                _clock.Advance(TimeSpan.FromDays(1)); // Exactly the exclusive deadline, inside the session's lifetime.
                return (_recovery, offerId, session);
            }
            case Rejection.ChangedReceipt:
            {
                var offerId = await Recovery();
                await RevokeAsync(database, _nominee);
                return (_recovery, offerId, session);
            }
            case Rejection.ExpectedReceiptAbsent:
                return (_recovery, await Recovery(Guid.NewGuid()), session);
            case Rejection.SupersededReceipt:
            {
                var stale = await RevokeAsync(database, _nominee);
                var offerId = await Recovery(stale);
                await RevokeAsync(database, _nominee);
                return (_recovery, offerId, session);
            }
            case Rejection.SessionRevoked:
                await ExecuteAdminAsync(database,
                    $"""UPDATE auth."Sessions" SET "RevokedAt" = '{Now:O}' WHERE "Id" = '{_nomineeSession}'""");
                return (_recovery, await Recovery(), session);
            case Rejection.StampRotated:
                await ExecuteAdminAsync(database,
                    $"""UPDATE auth."Users" SET "SecurityStamp" = 'rotated' WHERE "Id" = '{_nominee}'""");
                return (_recovery, await Recovery(), session);
            case Rejection.SessionExpired:
            {
                // The session ends at its exclusive deadline while the offer is still open.
                await ExecuteAdminAsync(database,
                    $"""UPDATE auth."Sessions" SET "ExpiresAt" = '{Now.AddHours(1):O}' WHERE "Id" = '{_nomineeSession}'""");
                var offerId = await Recovery();
                _clock.Advance(TimeSpan.FromHours(1));
                return (_recovery, offerId, session);
            }
            case Rejection.AdministrativeLock:
            {
                // The nomination already acknowledges the incident, so only the active lock rejects it.
                var lockId = await RevokeAsync(database, _nominee);
                var offerId = await Recovery(lockId);
                await ExecuteAdminAsync(database,
                    $"""INSERT INTO auth."AdministrativeLocks" ("UserId", "LockId") VALUES ('{_nominee}', '{lockId}')""");
                return (_recovery, offerId, session);
            }
            case Rejection.Unverified:
                await ExecuteAdminAsync(database,
                    $"""UPDATE auth."Users" SET "EmailConfirmed" = false WHERE "Id" = '{_nominee}'""");
                return (_recovery, await Recovery(), session);
            case Rejection.Invited:
                await ExecuteAdminAsync(database,
                    $"""UPDATE auth."Users" SET "InvitedAt" = '{Now:O}' WHERE "Id" = '{_nominee}'""");
                return (_recovery, await Recovery(), session);
            case Rejection.FirstOwnerOnActiveWorkspace:
                return (_recovery, await OfferAsync(database, _recovery, _nominee, OwnerOfferKind.FirstOwner), session);
            case Rejection.RecoveryOnPendingWorkspace:
                return (_pending, await OfferAsync(database, _pending, _nominee, OwnerOfferKind.Recovery), session);
            case Rejection.RecoverableOwnerExists:
            {
                var offerId = await Recovery();
                await ExecuteAdminAsync(database, $"""
                    UPDATE auth."WorkspaceMemberships" SET "Owner" = true
                    WHERE "TenantId" = '{_recovery}' AND "Id" = '{_otherMembership}'
                    """);
                return (_recovery, offerId, session);
            }
            case Rejection.SuspendedNomineeMembership:
                await ExecuteAdminAsync(database, $"""
                    INSERT INTO auth."WorkspaceMemberships" ("TenantId", "Id", "UserId", "Owner", "Suspended")
                    VALUES ('{_recovery}', '{Guid.NewGuid()}', '{_nominee}', false, true)
                    """);
                return (_recovery, await Recovery(), session);
            default:
                throw new ArgumentOutOfRangeException(nameof(rejection));
        }
    }

    /// <summary>
    /// Pending: no members. Recovery: active, owned only by an owner whose approval predates their revocation, next to
    /// an ordinary member who also owns B. B: active and owned by that member, so it never needs recovery, and it
    /// shares every account with Recovery: the stale owner is a stale owner there too and the nominee a plain member.
    /// </summary>
    private async Task<PostgresRestrictedRoleDatabase> SeedAsync()
    {
        var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        try
        {
            await using (var db = Admin(database))
            {
                db.AddRange(
                    new ApplicationUser { Id = _nominee, UserName = "nominee", EmailConfirmed = true, SecurityStamp = NomineeStamp },
                    new ApplicationUser { Id = _other, UserName = "other", EmailConfirmed = true, SecurityStamp = OtherStamp },
                    new ApplicationUser { Id = _oldOwner, UserName = "old-owner", EmailConfirmed = true, SecurityStamp = OldOwnerStamp },
                    Session(_nomineeSession, _nominee),
                    Session(_otherSession, _other),
                    Session(_oldOwnerSession, _oldOwner),
                    new Workspace { Id = _pending, Name = "Pending", Status = WorkspaceStatus.Pending },
                    new Workspace { Id = _recovery, Name = "Recovery", Status = WorkspaceStatus.Active },
                    new Workspace { Id = _b, Name = "B", Status = WorkspaceStatus.Active },
                    new WorkspaceMembership { TenantId = _recovery, Id = _oldOwnerMembership, UserId = _oldOwner, IsOwner = true },
                    new WorkspaceMembership { TenantId = _recovery, Id = _otherMembership, UserId = _other },
                    new WorkspaceMembership { TenantId = _b, Id = Guid.NewGuid(), UserId = _other, IsOwner = true },
                    new WorkspaceMembership { TenantId = _b, Id = Guid.NewGuid(), UserId = _oldOwner, IsOwner = true },
                    new WorkspaceMembership { TenantId = _b, Id = Guid.NewGuid(), UserId = _nominee });
                await db.SaveChangesAsync();
            }

            await RevokeAsync(database, _oldOwner);
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private UserSession Session(Guid id, Guid userId) => new()
    {
        Id = id,
        UserId = userId,
        CreatedAt = Now,
        ExpiresAt = Now.AddDays(7),
        IsPersistent = false
    };

    /// <summary>Stores an operator nomination with its global audit event, as the nominating operator would.</summary>
    private async Task<Guid> OfferAsync(PostgresRestrictedRoleDatabase database, Guid tenantId, Guid userId,
        OwnerOfferKind kind, Guid? expectedRevocationId = null)
    {
        var offerId = Guid.NewGuid();
        await using var db = Admin(database);
        db.Add(new AuditEvent { Id = offerId, Action = "OwnerNominated", CreatedAt = Now });
        db.Add(new WorkspaceOwnerOffer
        {
            TenantId = tenantId,
            Id = offerId,
            UserId = userId,
            ExpectedRevocationId = expectedRevocationId,
            WorkspaceName = "Offered",
            Kind = kind,
            ExpiresAt = Now.AddDays(1)
        });
        await db.SaveChangesAsync();
        return offerId;
    }

    /// <summary>Records a new latest ownership revocation for the account and returns its receipt.</summary>
    private async Task<Guid> RevokeAsync(PostgresRestrictedRoleDatabase database, Guid userId)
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

    private static async Task<Guid[]> RecoverableOwnersAsync(MyProjectDbContext db, Guid tenantId) =>
        await WorkspaceAuthorityReader.RecoverableOwners(db).Where(m => m.TenantId == tenantId)
            .Select(m => m.Id).OrderBy(id => id).ToArrayAsync();

    private static async Task<(Guid, bool, bool, Guid?)[]> MembershipsAsync(MyProjectDbContext db, Guid tenantId)
    {
        var rows = await db.Set<WorkspaceMembership>().AsNoTracking().Where(m => m.TenantId == tenantId).ToListAsync();
        return rows.Select(m => (m.Id, m.IsOwner, m.IsSuspended, m.OwnerApprovedAfterLockId)).OrderBy(m => m.Id).ToArray();
    }

    /// <summary>The snapshot rows of every other workspace and of every account's global state.</summary>
    private static async Task<string[]> OutsideAsync(PostgresRestrictedRoleDatabase database, Guid tenantId) =>
        (await SnapshotAsync(database)).Where(row => !row.Contains(tenantId.ToString(), StringComparison.Ordinal)).ToArray();

    /// <summary>Every row the acceptance may change, read past row security.</summary>
    private static async Task<string[]> SnapshotAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var db = Admin(database);
        var memberships = await db.Set<WorkspaceMembership>().AsNoTracking().ToListAsync();
        var workspaces = await db.Set<Workspace>().AsNoTracking().ToListAsync();
        var offers = await db.Set<WorkspaceOwnerOffer>().AsNoTracking().ToListAsync();
        var receipts = await db.Set<WorkspaceAuditEvent>().AsNoTracking().ToListAsync();
        return memberships.Select(m => $"m:{m.TenantId}/{m.Id}/{m.UserId}/{m.IsOwner}/{m.IsSuspended}/{m.OwnerApprovedAfterLockId}")
            .Concat(workspaces.Select(w => $"w:{w.Id}/{w.Status}"))
            .Concat(offers.Select(o => $"o:{o.TenantId}/{o.Id}/{o.UserId}"))
            .Concat(receipts.Select(r => $"r:{r.TenantId}/{r.Id}"))
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    // The superuser connection bypasses row security, for seeding and for reading committed state.
    private static MyProjectDbContext Admin(PostgresRestrictedRoleDatabase database) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(database.AdminConnectionString).Options);

    // Retrying like production, each on its own single-connection runtime pool.
    private static MyProjectDbContext Runtime(PostgresRestrictedRoleDatabase database, bool reuseScope = false,
        IInterceptor? commit = null)
    {
        var runtime = database.CreateRuntimeDataSource(o => o.NoResetOnClose = reuseScope);
        var options = new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(runtime, npgsql => npgsql.EnableRetryOnFailure());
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

    /// <summary>Fails every commit as transient before it reaches the server, so nothing commits.</summary>
    private sealed class FailCommit : DbTransactionInterceptor
    {
        public int Commits { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Commits++;
            throw new PostgresException("Connection lost during commit", "ERROR", "ERROR",
                PostgresErrorCodes.SerializationFailure);
        }
    }
}
