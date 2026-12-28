using System.Collections.Frozen;
using System.Data;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// Owner-initiated ownership transfer, run by the restricted runtime login against the forced row security artifacts.
/// An owner offers their own ownership to one member, the recipient accepts from their inbox, and only those two
/// memberships change. Every refusal writes nothing, nothing reaches the global audit log, and the platform can neither
/// cancel nor overwrite a transfer while an owner can still act.
/// </summary>
public sealed class WorkspaceOwnerTransferPostgresTests
{
    private const string OwnerStamp = "owner-stamp";
    private const string MemberStamp = "member-stamp";
    private const string CoOwnerStamp = "co-owner-stamp";
    private const string OtherStamp = "other-stamp";
    private const string OperatorStamp = "operator-stamp";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _member = Guid.NewGuid();
    private readonly Guid _coOwner = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();
    private readonly Guid _operator = Guid.NewGuid();
    private readonly Guid _ownerSession = Guid.NewGuid();
    private readonly Guid _memberSession = Guid.NewGuid();
    private readonly Guid _coOwnerSession = Guid.NewGuid();
    private readonly Guid _otherSession = Guid.NewGuid();
    private readonly Guid _operatorSession = Guid.NewGuid();
    private readonly Guid _w = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _ownerMembership = Guid.NewGuid();
    private readonly Guid _memberMembership = Guid.NewGuid();
    private readonly Guid _coOwnerMembership = Guid.NewGuid();
    private readonly Guid _otherMembership = Guid.NewGuid();
    private readonly Guid _memberInB = Guid.NewGuid();
    private readonly Guid _role = Guid.NewGuid();

    public enum Ineligible
    {
        Self,
        CoOwner,
        Suspended,
        Unverified,
        Invited,
        Locked,
        OtherWorkspace,
        Unknown
    }

    public enum Stale
    {
        NominatorDemoted,
        NominatorSuspended,
        NominatorLocked,
        NominatorRevokedAndReapproved,
        RecipientSuspended,
        RecipientPromoted,
        RecipientRevoked,
        RecipientUnverified,
        WorkspaceSuspended,
        Expired,
        OtherAccount,
        RecipientSessionRevoked
    }

    [PostgresFact]
    public async Task OfferThenAccept_PromotesRecipientAndDemotesOnlyTheConsentingOwner()
    {
        await using var database = await SeedAsync();
        var events = await AuditEventCountAsync(database);
        await using var db = Runtime(database, reuseScope: true);

        var offered = await OfferAsync(db, _memberMembership, ExpectedOwnerOffer.None);

        Assert.Equal(OwnershipTransferOutcome.Success, offered.Outcome);
        var offerId = offered.OfferId!.Value;
        Assert.Equal(0, await db.Set<Workspace>().CountAsync());
        await using (var verify = Admin(database))
        {
            var offer = await verify.Set<WorkspaceOwnerOffer>().AsNoTracking().SingleAsync();
            Assert.Equal((offerId, _w, _member, OwnerOfferKind.Transfer, "W", (Guid?)null),
                (offer.Id, offer.TenantId, offer.UserId, offer.Kind, offer.WorkspaceName, offer.ExpectedRevocationId));
            Assert.Equal(((Guid?)_ownerMembership, (Guid?)_memberMembership),
                (offer.NominatingMembershipId, offer.RecipientMembershipId));
            Assert.Equal(Now + WorkspaceProvisioningService.OfferLifetime, offer.ExpiresAt);
            var receipt = await verify.Set<WorkspaceAuditEvent>().SingleAsync();
            Assert.Equal((offerId, _ownerMembership, WorkspaceOwnershipTransferService.OfferedAction, (Guid?)_memberMembership),
                (receipt.Id, receipt.ActorMembershipId, receipt.Action, receipt.TargetId));
        }

        var catalog = await Provisioning(db).ListAsync(1, 10);
        Assert.Equal(OwnerOfferOutcome.Success, catalog.Outcome);
        Assert.All(catalog.Page!.Items, item =>
        {
            Assert.Null(item.OfferId);
            Assert.Null(item.OfferExpiresAt);
        });

        // The recipient sees a transfer, never a platform nomination, and only their own.
        var inbox = await Directory(db, _member, _memberSession, MemberStamp).ListOwnerOffersAsync(CancellationToken.None);
        Assert.Equal(new OwnershipOffer(offerId, _w, "W", false, Now + WorkspaceProvisioningService.OfferLifetime, true),
            Assert.Single(inbox));
        Assert.Empty(await Directory(db, _other, _otherSession, OtherStamp).ListOwnerOffersAsync(CancellationToken.None));

        Assert.Equal(WorkspaceWriteOutcome.Success,
            await Directory(db, _member, _memberSession, MemberStamp).AcceptAsync(offerId, CancellationToken.None));

        Assert.Equal(0, await db.Set<Workspace>().CountAsync());
        await using var after = Admin(database);
        Assert.Equal(
            new[]
            {
                (_ownerMembership, false, false, (Guid?)null),
                (_memberMembership, true, false, null),
                (_coOwnerMembership, true, false, null),
                (_otherMembership, false, false, null)
            }.OrderBy(m => m.Item1),
            await MembershipsAsync(after, _w));
        Assert.Equal(new[] { _memberMembership, _coOwnerMembership }.Order(), await RecoverableOwnersAsync(after, _w));
        Assert.False(await after.Set<WorkspaceOwnerOffer>().AnyAsync());
        Assert.Equal(WorkspaceStatus.Active, (await after.Set<Workspace>().SingleAsync(w => w.Id == _w)).Status);

        // No role is granted or taken: the demoted owner keeps their assignment, the new owner gets none.
        Assert.Equal(new[] { (_ownerMembership, _role) },
            (await after.Set<WorkspaceRoleAssignment>().AsNoTracking().ToListAsync())
                .Select(a => (a.MembershipId, a.RoleId)).ToArray());

        var receipts = await after.Set<WorkspaceAuditEvent>().AsNoTracking().ToListAsync();
        var accepted = Assert.Single(receipts, r => r.Action == WorkspaceOwnerTransferAcceptance.AcceptedAction);
        Assert.Equal((_memberMembership, (Guid?)offerId), (accepted.ActorMembershipId, accepted.TargetId));
        var demoted = Assert.Single(receipts, r => r.Action == WorkspaceOwnerTransferAcceptance.DemotedAction);
        Assert.Equal((_memberMembership, (Guid?)_ownerMembership), (demoted.ActorMembershipId, demoted.TargetId));
        Assert.Equal(3, receipts.Count);
        Assert.All(receipts, r => Assert.Equal(_w, r.TenantId));

        // The platform and personal logs hold no trace of the workspace decision.
        Assert.Equal(events, await AuditEventCountAsync(database));

        await using var reader = Runtime(database);
        var former = await reader.ReadWorkspaceAuthorityAsync(_owner, TenantScope.ForTenant(_w));
        Assert.Equal((_ownerMembership, false), (former?.MembershipId, former?.IsOwner));
        var current = await reader.ReadWorkspaceAuthorityAsync(_member, TenantScope.ForTenant(_w));
        Assert.Equal((_memberMembership, true), (current?.MembershipId, current?.IsOwner));
        Assert.Equal([AppPermissions.Roles.View], former!.ToAccess().Permissions);
        Assert.False(former.CanManageMembers);
        Assert.Empty(current!.RoleIds);
        Assert.Equal(0, current.Rank);
        Assert.Equal(RolePermissionPolicy.WorkspaceGrants.Order(StringComparer.Ordinal), current.ToAccess().Permissions);
    }

    [PostgresFact]
    public async Task Accept_SingleWorkspaceSwitch_RefusesHiddenTransfer()
    {
        await using var database = await SeedAsync();
        var offerId = await OfferIdAsync(database);
        await ExecuteAsync(database, $"""
            UPDATE auth."WorkspaceInstallation" SET "Multiple" = false, "DefaultWorkspaceId" = '{_b}'
            """);
        await using var db = Runtime(database);
        var directory = Directory(db, _member, _memberSession, MemberStamp);
        Assert.Empty(await directory.ListOwnerOffersAsync(CancellationToken.None));
        Assert.Equal(WorkspaceWriteOutcome.Missing, await directory.AcceptAsync(offerId, CancellationToken.None));
    }

    [PostgresFact]
    public async Task Accept_Replayed_IsMissingAndChangesNothing()
    {
        await using var database = await SeedAsync();
        var offerId = await OfferIdAsync(database);
        await using var db = Runtime(database);
        Assert.Equal(WorkspaceWriteOutcome.Success, await AcceptAsync(db, offerId));
        var before = await SnapshotAsync(database);

        Assert.Equal(WorkspaceWriteOutcome.Missing, await AcceptAsync(db, offerId));
        Assert.Equal(WorkspaceWriteOutcome.Missing,
            await Directory(db, _member, _memberSession, MemberStamp).AcceptAsync(offerId, CancellationToken.None));
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Accept_TransferThroughPlatformRedemption_IsMissing()
    {
        await using var database = await SeedAsync();
        var offerId = await OfferIdAsync(database);
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceWriteOutcome.Missing, await db.AcceptOwnerOfferAsync(_w, offerId,
            Session(_member, _memberSession, MemberStamp), _clock, CancellationToken.None));
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresTheory]
    [InlineData(Stale.NominatorDemoted)]
    [InlineData(Stale.NominatorSuspended)]
    [InlineData(Stale.NominatorLocked)]
    [InlineData(Stale.NominatorRevokedAndReapproved)]
    [InlineData(Stale.RecipientSuspended)]
    [InlineData(Stale.RecipientPromoted)]
    [InlineData(Stale.RecipientRevoked)]
    [InlineData(Stale.RecipientUnverified)]
    [InlineData(Stale.WorkspaceSuspended)]
    [InlineData(Stale.Expired)]
    [InlineData(Stale.OtherAccount)]
    [InlineData(Stale.RecipientSessionRevoked)]
    public async Task Accept_StaleAuthorityOrRecipient_IsMissingAndChangesNothing(Stale change)
    {
        await using var database = await SeedAsync();
        var offerId = await OfferIdAsync(database);
        var session = Session(_member, _memberSession, MemberStamp);
        switch (change)
        {
            case Stale.NominatorDemoted:
                await ExecuteAsync(database, MembershipSql(_ownerMembership, """ "Owner" = false"""));
                break;
            case Stale.NominatorSuspended:
                await ExecuteAsync(database, MembershipSql(_ownerMembership, """ "Suspended" = true"""));
                break;
            case Stale.NominatorLocked:
                await ExecuteAsync(database, LockSql(_owner, active: true));
                break;
            case Stale.NominatorRevokedAndReapproved:
            {
                // A later incident invalidates the offer even once the owner is approved again.
                _clock.Advance(TimeSpan.FromMinutes(1));
                var lockId = Guid.NewGuid();
                await ExecuteAsync(database, LockSql(_owner, active: false, lockId));
                await ExecuteAsync(database, MembershipSql(_ownerMembership, $""" "OwnerApprovedAfterLockId" = '{lockId}'"""));
                break;
            }
            case Stale.RecipientSuspended:
                await ExecuteAsync(database, MembershipSql(_memberMembership, """ "Suspended" = true"""));
                break;
            case Stale.RecipientPromoted:
                await ExecuteAsync(database, MembershipSql(_memberMembership, """ "Owner" = true"""));
                break;
            case Stale.RecipientRevoked:
                await ExecuteAsync(database, LockSql(_member, active: false));
                break;
            case Stale.RecipientUnverified:
                await ExecuteAsync(database, $"""UPDATE auth."Users" SET "EmailConfirmed" = false WHERE "Id" = '{_member}'""");
                break;
            case Stale.WorkspaceSuspended:
                await ExecuteAsync(database, $"""UPDATE auth."Workspaces" SET "Status" = 'Suspended' WHERE "Id" = '{_w}'""");
                break;
            case Stale.Expired:
                _clock.Advance(WorkspaceProvisioningService.OfferLifetime);
                await ExecuteAsync(database,
                    $"""UPDATE auth."Sessions" SET "ExpiresAt" = '{Now.AddDays(1):O}' WHERE "Id" = '{_memberSession}'""");
                break;
            case Stale.OtherAccount:
                session = Session(_other, _otherSession, OtherStamp);
                break;
            case Stale.RecipientSessionRevoked:
                await ExecuteAsync(database,
                    $"""UPDATE auth."Sessions" SET "RevokedAt" = '{Now:O}' WHERE "Id" = '{_memberSession}'""");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change));
        }

        var before = await SnapshotAsync(database);
        await using var db = Runtime(database, reuseScope: true);

        Assert.Equal(WorkspaceWriteOutcome.Missing,
            await db.AcceptOwnerTransferAsync(_w, offerId, session, _clock, CancellationToken.None));

        Assert.Equal(0, await db.Set<Workspace>().CountAsync());
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresTheory]
    [InlineData(Ineligible.Self)]
    [InlineData(Ineligible.CoOwner)]
    [InlineData(Ineligible.Suspended)]
    [InlineData(Ineligible.Unverified)]
    [InlineData(Ineligible.Invited)]
    [InlineData(Ineligible.Locked)]
    [InlineData(Ineligible.OtherWorkspace)]
    [InlineData(Ineligible.Unknown)]
    public async Task Offer_IneligibleRecipient_IsRefusedWithoutWriting(Ineligible ineligible)
    {
        await using var database = await SeedAsync();
        var recipient = _memberMembership;
        switch (ineligible)
        {
            case Ineligible.Self:
                recipient = _ownerMembership;
                break;
            case Ineligible.CoOwner:
                recipient = _coOwnerMembership;
                break;
            case Ineligible.Suspended:
                await ExecuteAsync(database, MembershipSql(_memberMembership, """ "Suspended" = true"""));
                break;
            case Ineligible.Unverified:
                await ExecuteAsync(database, $"""UPDATE auth."Users" SET "EmailConfirmed" = false WHERE "Id" = '{_member}'""");
                break;
            case Ineligible.Invited:
                await ExecuteAsync(database, $"""UPDATE auth."Users" SET "InvitedAt" = '{Now:O}' WHERE "Id" = '{_member}'""");
                break;
            case Ineligible.Locked:
                await ExecuteAsync(database, LockSql(_member, active: true));
                break;
            case Ineligible.OtherWorkspace:
                recipient = _memberInB;
                break;
            case Ineligible.Unknown:
                recipient = Guid.NewGuid();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(ineligible));
        }

        var before = await SnapshotAsync(database);
        await using var db = Runtime(database);

        Assert.Equal(new OwnershipTransferResult(OwnershipTransferOutcome.RecipientIneligible),
            await OfferAsync(db, recipient, ExpectedOwnerOffer.None));
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Offer_StaleOwnerAuthority_IsRefusedWithoutWriting()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        // Admitted as an owner, demoted before the write.
        await ExecuteAsync(database, MembershipSql(_ownerMembership, """ "Owner" = false"""));
        var before = await SnapshotAsync(database);
        Assert.Equal(OwnershipTransferOutcome.Forbidden, (await OfferAsync(db, _memberMembership, ExpectedOwnerOffer.None)).Outcome);
        Assert.Equal(before, await SnapshotAsync(database));

        // Owner again, but the ownership revocation of a past lock was never re-approved.
        await ExecuteAsync(database, MembershipSql(_ownerMembership, """ "Owner" = true"""));
        await ExecuteAsync(database, LockSql(_owner, active: false));
        before = await SnapshotAsync(database);
        Assert.Equal(OwnershipTransferOutcome.Missing, (await OfferAsync(db, _memberMembership, ExpectedOwnerOffer.None)).Outcome);
        Assert.Equal(before, await SnapshotAsync(database));

        // An ordinary member admitted as such never reaches the database.
        Assert.Equal(OwnershipTransferOutcome.Forbidden, (await Service(db, _member, _memberSession, MemberStamp,
            _memberMembership, isOwner: false).OfferAsync(_w, _memberMembership, _otherMembership, ExpectedOwnerOffer.None)).Outcome);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Offer_AtFifteenMinutes_CannotReplaceButCanStillWithdraw()
    {
        await using var database = await SeedAsync();
        var id = await OfferIdAsync(database);
        await using var db = Runtime(database);
        var before = await SnapshotAsync(database);
        _clock.Advance(TimeSpan.FromMinutes(14)); // Session was one minute old.
        var result = await OfferAsync(db, _otherMembership, ExpectedOwnerOffer.Exactly(id));
        Assert.Equal(OwnershipTransferOutcome.ReauthenticationRequired, result.Outcome);
        Assert.Equal(before, await SnapshotAsync(database));
        Assert.Equal(OwnershipTransferOutcome.Success, (await Owner(db).WithdrawAsync(_w, _ownerMembership, id)).Outcome);
    }

    [PostgresFact]
    public async Task Offer_OnePendingPerWorkspace_ReplacesOnlyTheCallersOwnOrADeadTransfer()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var first = (await OfferAsync(db, _memberMembership, ExpectedOwnerOffer.None)).OfferId!.Value;

        // A stale view and another owner's live transfer are conflicts.
        Assert.Equal(OwnershipTransferOutcome.Conflict, (await OfferAsync(db, _otherMembership, ExpectedOwnerOffer.None)).Outcome);
        Assert.Equal(OwnershipTransferOutcome.Conflict, (await CoOwner(db).OfferAsync(_w, _coOwnerMembership,
            _otherMembership, ExpectedOwnerOffer.Exactly(first))).Outcome);

        // The caller replaces their own, and the replaced transfer is recorded as withdrawn.
        var second = await OfferAsync(db, _otherMembership, ExpectedOwnerOffer.Exactly(first));
        Assert.Equal(OwnershipTransferOutcome.Success, second.Outcome);
        await using (var verify = Admin(database))
        {
            var offer = await verify.Set<WorkspaceOwnerOffer>().AsNoTracking().SingleAsync();
            Assert.Equal((second.OfferId, _other, (Guid?)_otherMembership), ((Guid?)offer.Id, offer.UserId, offer.RecipientMembershipId));
            var withdrawn = await verify.Set<WorkspaceAuditEvent>()
                .SingleAsync(e => e.Action == WorkspaceOwnershipTransferService.WithdrawnAction);
            Assert.Equal((_ownerMembership, (Guid?)first), (withdrawn.ActorMembershipId, withdrawn.TargetId));
        }

        // Once expired, another owner may replace it.
        _clock.Advance(WorkspaceProvisioningService.OfferLifetime);
        await ExecuteAsync(database, $"""
            UPDATE auth."Sessions" SET "CreatedAt" = '{Now:O}', "VerifiedSignInAt" = '{Now:O}',
                "ExpiresAt" = '{Now.AddDays(1):O}' WHERE "Id" = '{_coOwnerSession}'
            """);
        var third = await CoOwner(db).OfferAsync(_w, _coOwnerMembership, _memberMembership,
            ExpectedOwnerOffer.Exactly(second.OfferId!.Value));
        Assert.Equal(OwnershipTransferOutcome.Success, third.Outcome);
        await using var after = Admin(database);
        Assert.Equal((Guid?)_coOwnerMembership, (await after.Set<WorkspaceOwnerOffer>().SingleAsync()).NominatingMembershipId);
    }

    [PostgresFact]
    public async Task Offer_PlatformNominationPending_IsConflict()
    {
        await using var database = await SeedAsync();
        var nomination = Guid.NewGuid();
        await using (var admin = Admin(database))
        {
            admin.Add(new AuditEvent { Id = nomination, Action = "OwnerNominated", CreatedAt = Now });
            admin.Add(new WorkspaceOwnerOffer
            {
                TenantId = _w,
                Id = nomination,
                UserId = _member,
                ExpectedRevocationId = null,
                WorkspaceName = "W",
                Kind = OwnerOfferKind.Recovery,
                ExpiresAt = Now.AddDays(-1)
            });
            await admin.SaveChangesAsync();
        }

        var before = await SnapshotAsync(database);
        await using var db = Runtime(database);

        Assert.Equal(OwnershipTransferOutcome.Conflict,
            (await OfferAsync(db, _memberMembership, ExpectedOwnerOffer.Exactly(nomination))).Outcome);
        Assert.Equal(OwnershipTransferOutcome.Conflict, (await Owner(db).WithdrawAsync(_w, _ownerMembership, nomination)).Outcome);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Withdraw_OnlyTheOfferingOwner_RemovesTheirOwnTransfer()
    {
        await using var database = await SeedAsync();
        var offerId = await OfferIdAsync(database);
        await using var db = Runtime(database);
        var before = await SnapshotAsync(database);

        Assert.Equal(OwnershipTransferOutcome.Conflict, (await CoOwner(db).WithdrawAsync(_w, _coOwnerMembership, offerId)).Outcome);
        Assert.Equal(OwnershipTransferOutcome.Forbidden, (await Owner(db).WithdrawAsync(_w, _coOwnerMembership, offerId)).Outcome);
        Assert.Equal(before, await SnapshotAsync(database));

        Assert.Equal(new OwnershipTransferResult(OwnershipTransferOutcome.Success, offerId),
            await Owner(db).WithdrawAsync(_w, _ownerMembership, offerId));
        Assert.Equal(OwnershipTransferOutcome.Conflict, (await Owner(db).WithdrawAsync(_w, _ownerMembership, offerId)).Outcome);
        Assert.Equal(WorkspaceWriteOutcome.Missing, await AcceptAsync(db, offerId));

        await using var verify = Admin(database);
        Assert.False(await verify.Set<WorkspaceOwnerOffer>().AnyAsync());
        var withdrawn = await verify.Set<WorkspaceAuditEvent>()
            .SingleAsync(e => e.Action == WorkspaceOwnershipTransferService.WithdrawnAction);
        Assert.Equal((_ownerMembership, (Guid?)offerId), (withdrawn.ActorMembershipId, withdrawn.TargetId));
        Assert.Equal(new[] { _ownerMembership, _coOwnerMembership }.Order(), await RecoverableOwnersAsync(verify, _w));
    }

    [PostgresTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RemovingEitherMembership_UnderRowSecurity_RemovesTheTransfer(bool leave, bool nominator)
    {
        var removed = nominator ? _ownerMembership : _memberMembership;
        await using var database = await SeedAsync();
        var offerId = await OfferIdAsync(database);
        await using var db = Runtime(database);

        // A workspace-scoped removal never sees the offer row, and account scope cannot change or delete it.
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(
                leave ? IsolationLevel.Serializable : IsolationLevel.ReadCommitted);
            if (leave)
            {
                await DirectoryTransaction.BindDeletionAsync(db, _member, CancellationToken.None);
            }
            else
            {
                await DirectoryTransaction.BindWorkspaceAsync(db, _w, CancellationToken.None);
                Assert.False(await db.Set<WorkspaceOwnerOffer>().AnyAsync());
            }

            Assert.Equal(1, await db.Set<WorkspaceMembership>()
                .Where(m => m.TenantId == _w && m.Id == removed).ExecuteDeleteAsync());
            await transaction.CommitAsync();
        });

        await using var verify = Admin(database);
        Assert.False(await verify.Set<WorkspaceOwnerOffer>().AnyAsync(o => o.Id == offerId));
        Assert.True(await verify.Set<WorkspaceAuditEvent>().AnyAsync(e => e.Id == offerId));
        Assert.Equal(WorkspaceWriteOutcome.Missing, await AcceptAsync(db, offerId));
    }

    [PostgresTheory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public async Task Schema_InconsistentTransferMemberships_AreRefused(bool transfer, bool nominating, bool recipient)
    {
        var kind = transfer ? OwnerOfferKind.Transfer : OwnerOfferKind.Recovery;
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        var id = Guid.NewGuid();
        await admin.Database.ExecuteSqlAsync($"""
            INSERT INTO audit."WorkspaceAuditEvents" ("TenantId", "Id", "ActorMembershipId", "Action", "OccurredAt")
            VALUES ({_w}, {id}, {_ownerMembership}, 'workspace.owner_transfer_offered', {Now})
            """);
        admin.Add(new AuditEvent { Id = id, Action = "OwnerNominated", CreatedAt = Now });
        await admin.SaveChangesAsync();
        admin.Add(Offer(id, kind, nominating ? _ownerMembership : null, recipient ? _memberMembership : null));

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => admin.SaveChangesAsync());

        Assert.Equal(PostgresErrorCodes.CheckViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Schema_OfferWithoutItsDecisionRecord_IsRefused(bool transfer)
    {
        var kind = transfer ? OwnerOfferKind.Transfer : OwnerOfferKind.Recovery;
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        var id = Guid.NewGuid();

        // Each kind needs its own record: a platform nomination a global event, a transfer a workspace receipt.
        if (kind == OwnerOfferKind.Recovery)
        {
            await admin.Database.ExecuteSqlAsync($"""
                INSERT INTO audit."WorkspaceAuditEvents" ("TenantId", "Id", "ActorMembershipId", "Action", "OccurredAt")
                VALUES ({_w}, {id}, {_ownerMembership}, 'workspace.owner_transfer_offered', {Now})
                """);
        }
        else
        {
            admin.Add(new AuditEvent { Id = id, Action = "OwnerNominated", CreatedAt = Now });
            await admin.SaveChangesAsync();
        }

        admin.Add(kind == OwnerOfferKind.Transfer
            ? Offer(id, kind, _ownerMembership, _memberMembership)
            : Offer(id, kind, null, null));
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => admin.SaveChangesAsync());

        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation,
            Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    [PostgresFact]
    public async Task Offer_AbandonedByAnOwnerWhoIsNoLongerRecoverable_IsReplaceableByAnotherOwner()
    {
        await using var database = await SeedAsync();
        var offerId = await OfferIdAsync(database);
        await ExecuteAsync(database, LockSql(_owner, active: false));
        await using var db = Runtime(database);

        var replaced = await CoOwner(db).OfferAsync(_w, _coOwnerMembership, _otherMembership,
            ExpectedOwnerOffer.Exactly(offerId));

        Assert.Equal(OwnershipTransferOutcome.Success, replaced.Outcome);
        await using var verify = Admin(database);
        var offer = await verify.Set<WorkspaceOwnerOffer>().AsNoTracking().SingleAsync();
        Assert.Equal((replaced.OfferId, (Guid?)_coOwnerMembership, (Guid?)_otherMembership),
            ((Guid?)offer.Id, offer.NominatingMembershipId, offer.RecipientMembershipId));
        var withdrawn = await verify.Set<WorkspaceAuditEvent>()
            .SingleAsync(e => e.Action == WorkspaceOwnershipTransferService.WithdrawnAction);
        Assert.Equal((_coOwnerMembership, (Guid?)offerId), (withdrawn.ActorMembershipId, withdrawn.TargetId));
    }

    [PostgresFact]
    public async Task Platform_CannotCancelOrOverwriteATransferWhileAnOwnerIsRecoverable()
    {
        await using var database = await SeedAsync();
        var offerId = await OfferIdAsync(database);
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database);

        Assert.Equal(OwnerOfferOutcome.Conflict, (await Provisioning(db).CancelOwnerOfferAsync(_w, offerId)).Outcome);
        Assert.Equal(OwnerOfferOutcome.Conflict,
            (await Provisioning(db).IssueOwnerOfferAsync(_w, _other, ExpectedOwnerOffer.Exactly(offerId))).Outcome);
        Assert.Equal(OwnerOfferOutcome.Conflict,
            (await Provisioning(db).IssueOwnerOfferAsync(_w, _other, ExpectedOwnerOffer.None)).Outcome);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Platform_FrozenWorkspace_ReplacesTheDeadTransferWithRecoveryWithoutNamingIt()
    {
        await using var database = await SeedAsync();
        var offerId = await OfferIdAsync(database);
        await ExecuteAsync(database, LockSql(_owner, active: false));
        await ExecuteAsync(database, LockSql(_coOwner, active: false));
        await using var db = Runtime(database);

        // The platform never names the transfer, so stating it is a conflict, and stating none replaces it.
        Assert.Equal(OwnerOfferOutcome.Conflict,
            (await Provisioning(db).IssueOwnerOfferAsync(_w, _other, ExpectedOwnerOffer.Exactly(offerId))).Outcome);
        Assert.Equal(OwnerOfferOutcome.Conflict, (await Provisioning(db).CancelOwnerOfferAsync(_w, offerId)).Outcome);
        var recovery = await Provisioning(db).IssueOwnerOfferAsync(_w, _other, ExpectedOwnerOffer.None);

        Assert.Equal(OwnerOfferOutcome.Success, recovery.Outcome);
        await using var verify = Admin(database);
        var offer = await verify.Set<WorkspaceOwnerOffer>().AsNoTracking().SingleAsync();
        Assert.Equal((recovery.OfferId, OwnerOfferKind.Recovery, _other, (Guid?)null),
            ((Guid?)offer.Id, offer.Kind, offer.UserId, offer.NominatingMembershipId));
        var issued = await verify.AuditEvents.SingleAsync(e => e.Id == recovery.OfferId);
        var metadata = JsonDocument.Parse(issued.Metadata!).RootElement.EnumerateObject().Select(p => p.Name).ToArray();
        Assert.Equal(new[] { "tenantId", "authorityScope" }, metadata);
        Assert.DoesNotContain(offerId.ToString(), issued.Metadata!, StringComparison.OrdinalIgnoreCase);
    }

    [PostgresFact]
    public async Task Accept_ConcurrentAttempts_ExactlyOneSucceeds()
    {
        await using var database = await SeedAsync();
        var offerId = await OfferIdAsync(database);
        await using var first = Runtime(database);
        await using var second = Runtime(database);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{_w}' FOR UPDATE""");

        var attempts = new[] { AcceptAsync(first, offerId), AcceptAsync(second, offerId) };
        await WaitUntilRuntimeBlocksAsync(database, waiters: 2);
        await blocker.CommitAsync();
        var outcomes = await Task.WhenAll(attempts).WaitAsync(Timeout);

        Assert.Equal(new[] { WorkspaceWriteOutcome.Success, WorkspaceWriteOutcome.Missing }.Order(), outcomes.Order());
        await using var verify = Admin(database);
        Assert.Equal(1, await verify.Set<WorkspaceAuditEvent>()
            .CountAsync(e => e.Action == WorkspaceOwnerTransferAcceptance.DemotedAction));
        Assert.Equal(new[] { _memberMembership, _coOwnerMembership }.Order(), await RecoverableOwnersAsync(verify, _w));
    }

    [PostgresFact]
    public async Task AcceptAndWithdraw_Racing_ExactlyOneCommits()
    {
        await using var database = await SeedAsync();
        var offerId = await OfferIdAsync(database);
        await using var accepting = Runtime(database);
        await using var withdrawing = Runtime(database);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{_w}' FOR UPDATE""");

        var accept = AcceptAsync(accepting, offerId);
        var withdraw = Owner(withdrawing).WithdrawAsync(_w, _ownerMembership, offerId);
        await WaitUntilRuntimeBlocksAsync(database, waiters: 2);
        await blocker.CommitAsync();
        var accepted = await accept.WaitAsync(Timeout) == WorkspaceWriteOutcome.Success;
        var withdrawn = (await withdraw.WaitAsync(Timeout)).Outcome == OwnershipTransferOutcome.Success;

        Assert.NotEqual(accepted, withdrawn);
        await using var verify = Admin(database);
        Assert.False(await verify.Set<WorkspaceOwnerOffer>().AnyAsync());
        Assert.Equal(accepted, await verify.Set<WorkspaceMembership>().AnyAsync(m => m.Id == _memberMembership && m.IsOwner));
        Assert.Equal(!accepted, await verify.Set<WorkspaceMembership>().AnyAsync(m => m.Id == _ownerMembership && m.IsOwner));
    }

    /// <summary>
    /// Each change holds a row lock one of the acceptance's locks conflicts with, so the acceptance is observed waiting
    /// before the change commits and must decide from the committed result.
    /// </summary>
    [PostgresTheory]
    [InlineData("nominator-lock", "auth.\"Users\"", "FOR NO KEY UPDATE")]
    [InlineData("recipient-lock", "auth.\"Users\"", "FOR NO KEY UPDATE")]
    [InlineData("demotion", "auth.\"WorkspaceMemberships\"", "FOR UPDATE")]
    [InlineData("withdraw", "auth.\"WorkspaceOwnerOffers\"", "FOR UPDATE")]
    public async Task Accept_ChangeCommittedWhileWaiting_IsMissing(string change, string lockedTable, string lockMode)
    {
        await using var database = await SeedAsync();
        var offerId = await OfferIdAsync(database);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync(change switch
        {
            "nominator-lock" => LockSql(_owner, active: true),
            "recipient-lock" => LockSql(_member, active: true),
            "demotion" => $"""
                SELECT 1 FROM auth."WorkspaceMemberships" WHERE "Id" = '{_ownerMembership}' FOR UPDATE;
                {MembershipSql(_ownerMembership, """ "Owner" = false""")}
                """,
            "withdraw" => $"""DELETE FROM auth."WorkspaceOwnerOffers" WHERE "Id" = '{offerId}'""",
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        });

        await using var db = Runtime(database);
        var accept = AcceptAsync(db, offerId);
        var waiting = await WaitUntilRuntimeBlocksAsync(database);
        Assert.False(accept.IsCompleted);
        Assert.Contains(lockedTable, waiting, StringComparison.Ordinal);
        Assert.EndsWith(lockMode, waiting.TrimEnd(), StringComparison.Ordinal);
        await blocker.CommitAsync();

        Assert.Equal(WorkspaceWriteOutcome.Missing, await accept.WaitAsync(Timeout));
        await using var verify = Admin(database);
        Assert.False(await verify.Set<WorkspaceMembership>().AnyAsync(m => m.Id == _memberMembership && m.IsOwner));
        Assert.Equal(1, await verify.Set<WorkspaceAuditEvent>().CountAsync());
    }

    [PostgresFact]
    public async Task Offer_RecipientLockedWhileWaiting_IsIneligible()
    {
        await using var database = await SeedAsync();
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync(LockSql(_member, active: true));

        await using var db = Runtime(database);
        var offer = OfferAsync(db, _memberMembership, ExpectedOwnerOffer.None);
        var waiting = await WaitUntilRuntimeBlocksAsync(database);
        Assert.Contains("auth.\"Users\"", waiting, StringComparison.Ordinal);
        await blocker.CommitAsync();

        Assert.Equal(OwnershipTransferOutcome.RecipientIneligible, (await offer.WaitAsync(Timeout)).Outcome);
        await using var verify = Admin(database);
        Assert.False(await verify.Set<WorkspaceOwnerOffer>().AnyAsync());
        Assert.False(await verify.Set<WorkspaceAuditEvent>().AnyAsync());
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    private static ValidatedSession Session(Guid userId, Guid sessionId, string stamp) =>
        new(userId, sessionId, HashHelper.Sha256(stamp));

    private Task<WorkspaceWriteOutcome> AcceptAsync(MyProjectDbContext db, Guid offerId) =>
        db.AcceptOwnerTransferAsync(_w, offerId, Session(_member, _memberSession, MemberStamp), _clock,
            CancellationToken.None);

    private Task<OwnershipTransferResult> OfferAsync(MyProjectDbContext db, Guid recipientMembershipId,
        ExpectedOwnerOffer expected) =>
        Owner(db).OfferAsync(_w, _ownerMembership, recipientMembershipId, expected);

    /// <summary>Offers the owner's ownership to the member through the service and returns the offer.</summary>
    private async Task<Guid> OfferIdAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var db = Runtime(database);
        var result = await OfferAsync(db, _memberMembership, ExpectedOwnerOffer.None);
        Assert.Equal(OwnershipTransferOutcome.Success, result.Outcome);
        return result.OfferId!.Value;
    }

    private WorkspaceOwnershipTransferService Owner(MyProjectDbContext db) =>
        Service(db, _owner, _ownerSession, OwnerStamp, _ownerMembership, isOwner: true);

    private WorkspaceOwnershipTransferService CoOwner(MyProjectDbContext db) =>
        Service(db, _coOwner, _coOwnerSession, CoOwnerStamp, _coOwnerMembership, isOwner: true);

    /// <summary>The service as an admitted request of the given member would see it.</summary>
    private WorkspaceOwnershipTransferService Service(MyProjectDbContext db, Guid userId, Guid sessionId, string stamp,
        Guid membershipId, bool isOwner)
    {
        var http = new DefaultHttpContext();
        http.Features.Set(Session(userId, sessionId, stamp));
        var admission = new WorkspaceAdmission();
        admission.Bind(new WorkspaceAuthority(_w, "W", userId, membershipId, isOwner, 0, FrozenSet<Guid>.Empty,
            FrozenSet<string>.Empty));
        return new WorkspaceOwnershipTransferService(db, _clock, admission, new HttpContextAccessor { HttpContext = http });
    }

    private WorkspaceDirectory Directory(MyProjectDbContext db, Guid userId, Guid sessionId, string stamp)
    {
        var user = Substitute.For<IUserContext>();
        user.AuthenticatedUserId.Returns(userId);
        var http = new DefaultHttpContext();
        http.Features.Set(Session(userId, sessionId, stamp));
        return new WorkspaceDirectory(db, user, _clock, new HttpContextAccessor { HttpContext = http });
    }

    private WorkspaceProvisioningService Provisioning(MyProjectDbContext db)
    {
        var http = new DefaultHttpContext();
        http.Features.Set(Session(_operator, _operatorSession, OperatorStamp));
        return new WorkspaceProvisioningService(db, new PlatformOperatorGuard(db), _clock,
            new HttpContextAccessor { HttpContext = http });
    }

    private WorkspaceOwnerOffer Offer(Guid id, OwnerOfferKind kind, Guid? nominating, Guid? recipient) => new()
    {
        TenantId = _w,
        Id = id,
        UserId = _member,
        ExpectedRevocationId = null,
        WorkspaceName = "W",
        Kind = kind,
        ExpiresAt = Now.AddDays(1),
        NominatingMembershipId = nominating,
        RecipientMembershipId = recipient
    };

    private string MembershipSql(Guid membershipId, string set) =>
        $"""UPDATE auth."WorkspaceMemberships" SET {set} WHERE "Id" = '{membershipId}'""";

    /// <summary>
    /// SQL recording an administrative lock incident the way account administration does: the account row first, the
    /// permanent receipt, the latest ownership revocation and, while <paramref name="active"/>, the lock itself.
    /// </summary>
    private string LockSql(Guid userId, bool active, Guid? lockId = null)
    {
        var id = lockId ?? Guid.NewGuid();
        var activeLock = active
            ? $"""INSERT INTO auth."AdministrativeLocks" ("UserId", "LockId") VALUES ('{userId}', '{id}');"""
            : "";
        return $"""
            SELECT 1 FROM auth."Users" WHERE "Id" = '{userId}' FOR UPDATE;
            INSERT INTO audit."AuditEvents" ("Id", "Action", "CreatedAt") VALUES ('{id}', 'AdminLockUser', '{Now:O}');
            {activeLock}
            INSERT INTO auth."OwnershipRevocations" ("UserId", "LockId") VALUES ('{userId}', '{id}')
            ON CONFLICT ("UserId") DO UPDATE SET "LockId" = EXCLUDED."LockId";
            """;
    }

    /// <summary>
    /// W: active, owned by the owner and a co-owner, with the member and another member. The owner holds one workspace
    /// role. B: active, owned by the other member, with the member, so a membership of B never qualifies in W. The
    /// operator holds a platform operator role and a recently verified session. The installation allows multiple
    /// workspaces.
    /// </summary>
    private async Task<PostgresRestrictedRoleDatabase> SeedAsync()
    {
        var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        try
        {
            await using var db = Admin(database);
            db.AddRange(
                User(_owner, "owner", OwnerStamp), User(_member, "member", MemberStamp),
                User(_coOwner, "co-owner", CoOwnerStamp), User(_other, "other", OtherStamp),
                User(_operator, "operator", OperatorStamp),
                UserSession(_ownerSession, _owner), UserSession(_memberSession, _member),
                UserSession(_coOwnerSession, _coOwner), UserSession(_otherSession, _other),
                UserSession(_operatorSession, _operator),
                new Workspace { Id = _w, Name = "W", Status = WorkspaceStatus.Active },
                new Workspace { Id = _b, Name = "B", Status = WorkspaceStatus.Active },
                new WorkspaceMembership { TenantId = _w, Id = _ownerMembership, UserId = _owner, IsOwner = true },
                new WorkspaceMembership { TenantId = _w, Id = _memberMembership, UserId = _member },
                new WorkspaceMembership { TenantId = _w, Id = _coOwnerMembership, UserId = _coOwner, IsOwner = true },
                new WorkspaceMembership { TenantId = _w, Id = _otherMembership, UserId = _other },
                new WorkspaceMembership { TenantId = _b, Id = Guid.NewGuid(), UserId = _other, IsOwner = true },
                new WorkspaceMembership { TenantId = _b, Id = _memberInB, UserId = _member },
                new WorkspaceRole { TenantId = _w, Id = _role, Name = "Editor", NormalizedName = "EDITOR", Rank = 1 },
                new WorkspaceRoleAssignment { TenantId = _w, MembershipId = _ownerMembership, RoleId = _role },
                new WorkspaceRolePermission { TenantId = _w, RoleId = _role, Permission = AppPermissions.Roles.View });
            TestRoles.AddOperatorRole(db, _operator);
            await db.SaveChangesAsync();
            db.Add(new WorkspaceInstallation { DefaultWorkspaceId = _w, Multiple = true });
            await db.SaveChangesAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private static ApplicationUser User(Guid id, string name, string stamp) =>
        new() { Id = id, UserName = name, EmailConfirmed = true, SecurityStamp = stamp };

    private UserSession UserSession(Guid id, Guid userId) => new()
    {
        Id = id,
        UserId = userId,
        CreatedAt = Now.AddMinutes(-1),
        ExpiresAt = Now.AddDays(7),
        IsPersistent = false,
        VerifiedSignInAt = Now.AddMinutes(-1)
    };

    private static async Task<int> AuditEventCountAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var db = Admin(database);
        return await db.AuditEvents.CountAsync();
    }

    private static async Task ExecuteAsync(PostgresRestrictedRoleDatabase database, string sql)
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

    /// <summary>Every row a transfer decision can write, read past row security.</summary>
    private static async Task<string[]> SnapshotAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var db = Admin(database);
        var memberships = await db.Set<WorkspaceMembership>().AsNoTracking().ToListAsync();
        var workspaces = await db.Set<Workspace>().AsNoTracking().ToListAsync();
        var offers = await db.Set<WorkspaceOwnerOffer>().AsNoTracking().ToListAsync();
        var receipts = await db.Set<WorkspaceAuditEvent>().AsNoTracking().ToListAsync();
        var assignments = await db.Set<WorkspaceRoleAssignment>().AsNoTracking().ToListAsync();
        var events = await db.AuditEvents.AsNoTracking().Select(e => e.Id).ToListAsync();
        return memberships.Select(m => $"m:{m.TenantId}/{m.Id}/{m.UserId}/{m.IsOwner}/{m.IsSuspended}/{m.OwnerApprovedAfterLockId}")
            .Concat(workspaces.Select(w => $"w:{w.Id}/{w.Status}"))
            .Concat(offers.Select(o => $"o:{o.TenantId}/{o.Id}/{o.UserId}/{o.Kind}/{o.NominatingMembershipId}/{o.RecipientMembershipId}"))
            .Concat(receipts.Select(r => $"r:{r.TenantId}/{r.Id}/{r.Action}"))
            .Concat(assignments.Select(a => $"a:{a.MembershipId}/{a.RoleId}"))
            .Concat(events.Select(e => $"e:{e}"))
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    // The superuser connection bypasses row security, for seeding and for reading committed state.
    private static MyProjectDbContext Admin(PostgresRestrictedRoleDatabase database) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(database.AdminConnectionString).Options);

    // Retrying like production, each on its own single-connection runtime pool.
    private static MyProjectDbContext Runtime(PostgresRestrictedRoleDatabase database, bool reuseScope = false)
    {
        var runtime = database.CreateRuntimeDataSource(o => o.NoResetOnClose = reuseScope);
        return new MyProjectDbContext(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(runtime, npgsql => npgsql.EnableRetryOnFailure()).Options);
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

        Assert.Fail("The runtime login never waited for the held lock.");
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
}
