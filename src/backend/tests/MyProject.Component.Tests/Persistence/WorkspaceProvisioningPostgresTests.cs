using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Audit;
using MyProject.Application.Identity;
using MyProject.Application.Tenancy;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// Platform operator ownership decisions, run by the restricted runtime login against the forced row security
/// artifact. Every refusal writes nothing, and no success confers membership or workspace authority on anyone.
/// </summary>
public sealed partial class WorkspaceProvisioningPostgresTests
{
    private const string Stamp = "operator-stamp";
    private const string NewName = "New workspace";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly Guid _operator = Guid.NewGuid();
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly Guid _nominee = Guid.NewGuid();
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _default = Guid.NewGuid();
    private readonly Guid _ownerMembershipId = Guid.NewGuid();

    public enum Refusal
    {
        Legacy,
        SingleWorkspace,
        NotOperator,
        LockedOperator,
        StaleStamp,
        RevokedSession,
        NoVerifiedSignIn,
        OldVerifiedSignIn,
        Self,
        UnknownNominee,
        UnverifiedNominee,
        InvitedNominee,
        LockedNominee
    }

    public enum Race
    {
        OperatorLocked,
        OperatorDemoted,
        NomineeLocked,
        SessionRevoked
    }

    public enum WorkspaceRace
    {
        OfferReplaced,
        OfferCancelled,
        OwnerReapproved
    }

    [PostgresFact]
    public async Task Directory_OnlyTheVerifiedOperatorSeesPendingDecisions_WithoutJoining()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var service = Service(db);
        var created = await service.CreatePendingWorkspaceAsync("Default", _nominee);
        var first = await service.ListAsync(1, 1);
        var second = await service.ListAsync(2, 1);
        Assert.Equal(OwnerOfferOutcome.Success, first.Outcome);
        Assert.True(first.Page!.Multiple);
        Assert.Equal(2, first.Page.TotalCount);
        var rows = new[] { Assert.Single(first.Page.Items), Assert.Single(second.Page!.Items) };
        Assert.Equal(rows.OrderBy(r => r.Id), rows);
        var pending = Assert.Single(rows, r => r.Id == created.TenantId);
        Assert.Equal("Pending", pending.Status);
        Assert.Equal(created.OfferId, pending.OfferId);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime.AddHours(72), pending.OfferExpiresAt);
        Assert.Null(Assert.Single(rows, r => r.Id == _default).OfferId);
        Assert.Empty((await service.ListAsync(int.MaxValue, 100)).Page!.Items);
        Assert.Empty(await db.Set<Workspace>().ToListAsync());
        Assert.Empty(await db.Set<WorkspaceOwnerOffer>().ToListAsync());

        await ExecuteAsync(database, """UPDATE auth."WorkspaceInstallation" SET "Multiple" = false""");
        var single = await service.ListAsync(1, 10);
        Assert.False(single.Page!.Multiple);
        Assert.Equal(1, single.Page.TotalCount);
        Assert.Equal(_default, Assert.Single(single.Page.Items).Id);

        await using var admin = Admin(database);
        await admin.UserRoles.Where(r => r.UserId == _operator).ExecuteDeleteAsync();
        var demoted = await service.ListAsync(1, 10);
        Assert.Equal(OwnerOfferOutcome.Forbidden, demoted.Outcome);
        Assert.Null(demoted.Page);
        await admin.Set<UserSession>().ExecuteUpdateAsync(setters => setters.SetProperty(s => s.RevokedAt, _clock.GetUtcNow().UtcDateTime));
        Assert.Equal(OwnerOfferOutcome.Unauthenticated, (await service.ListAsync(1, 10)).Outcome);
    }

    [PostgresFact]
    public async Task Create_EligibleOperator_CreatesPendingWorkspaceAndOfferWithoutAnyAccess()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database, reuseScope: true);

        var result = await CreateAsync(db);

        Assert.Equal(OwnerOfferOutcome.Success, result.Outcome);
        var tenantId = Assert.NotNull(result.TenantId);
        var offerId = Assert.NotNull(result.OfferId);
        Assert.NotEqual(_default, tenantId);
        // The connection kept no workspace scope.
        Assert.Equal(0, await db.Set<Workspace>().CountAsync());

        await using var admin = Admin(database);
        var workspace = await admin.Set<Workspace>().SingleAsync(w => w.Id == tenantId);
        Assert.Equal((NewName, WorkspaceStatus.Pending), (workspace.Name, workspace.Status));
        var offer = await admin.Set<WorkspaceOwnerOffer>().SingleAsync();
        Assert.Equal((tenantId, offerId, _nominee, (Guid?)null, NewName, OwnerOfferKind.FirstOwner),
            (offer.TenantId, offer.Id, offer.UserId, offer.ExpectedRevocationId, offer.WorkspaceName, offer.Kind));
        Assert.Equal(_clock.GetUtcNow().UtcDateTime.AddHours(72), offer.ExpiresAt);
        Assert.False(await admin.Set<WorkspaceMembership>().AnyAsync(m => m.TenantId == tenantId));
        Assert.False(await admin.Set<WorkspaceRole>().AnyAsync(r => r.TenantId == tenantId));

        var audit = await admin.AuditEvents.SingleAsync(e => e.Id == offerId);
        Assert.Equal((AuditActions.AdminCreateWorkspace, (Guid?)_operator, AuditTargetTypes.User, (Guid?)_nominee),
            (audit.Action, audit.UserId, audit.TargetEntityType, audit.TargetEntityId));
        Assert.Equal(Json(new { tenantId, authorityScope = AuditAuthorityScopes.Platform }), Json(audit.Metadata));

        await using var reader = Runtime(database);
        Assert.Null(await reader.ReadWorkspaceAuthorityAsync(_operator, TenantScope.ForTenant(tenantId)));
        Assert.Null(await reader.ReadWorkspaceAuthorityAsync(_nominee, TenantScope.ForTenant(tenantId)));
        var inbox = await Directory(reader, _nominee).ListOwnerOffersAsync(CancellationToken.None);
        Assert.Equal(offerId, Assert.Single(inbox).Id);
        Assert.Empty(await Directory(reader, _nominee).ListMineAsync(CancellationToken.None));
        Assert.Empty(await Directory(reader, _operator).ListOwnerOffersAsync(CancellationToken.None));
    }

    [PostgresFact]
    public async Task Create_PeerOperatorNomination_IsRefused()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        var role = await admin.UserRoles.SingleAsync(r => r.UserId == _operator);
        admin.UserRoles.Add(new Microsoft.AspNetCore.Identity.IdentityUserRole<Guid> { UserId = _nominee, RoleId = role.RoleId });
        await admin.SaveChangesAsync();
        await using var db = Runtime(database);
        Assert.Equal(OwnerOfferOutcome.NomineeIneligible, (await CreateAsync(db)).Outcome);
        Assert.Empty(await admin.Set<WorkspaceOwnerOffer>().ToListAsync());
    }

    [PostgresFact]
    public async Task Create_NomineeWithRevokedOwnership_SnapshotsTheLatestRevocation()
    {
        await using var database = await SeedAsync();
        var lockId = await RevokeOwnershipAsync(database, _nominee);
        await using var db = Runtime(database);

        var result = await CreateAsync(db);

        Assert.Equal(OwnerOfferOutcome.Success, result.Outcome);
        await using var admin = Admin(database);
        Assert.Equal(lockId, (await admin.Set<WorkspaceOwnerOffer>().SingleAsync()).ExpectedRevocationId);
    }

    [PostgresTheory]
    [InlineData(Refusal.Legacy, nameof(OwnerOfferOutcome.Unavailable))]
    [InlineData(Refusal.SingleWorkspace, nameof(OwnerOfferOutcome.Unavailable))]
    [InlineData(Refusal.NotOperator, nameof(OwnerOfferOutcome.Forbidden))]
    [InlineData(Refusal.LockedOperator, nameof(OwnerOfferOutcome.Unauthenticated))]
    [InlineData(Refusal.StaleStamp, nameof(OwnerOfferOutcome.Unauthenticated))]
    [InlineData(Refusal.RevokedSession, nameof(OwnerOfferOutcome.Unauthenticated))]
    [InlineData(Refusal.NoVerifiedSignIn, nameof(OwnerOfferOutcome.ReauthenticationRequired))]
    [InlineData(Refusal.OldVerifiedSignIn, nameof(OwnerOfferOutcome.ReauthenticationRequired))]
    [InlineData(Refusal.Self, nameof(OwnerOfferOutcome.NomineeIneligible))]
    [InlineData(Refusal.UnknownNominee, nameof(OwnerOfferOutcome.NomineeIneligible))]
    [InlineData(Refusal.UnverifiedNominee, nameof(OwnerOfferOutcome.NomineeIneligible))]
    [InlineData(Refusal.InvitedNominee, nameof(OwnerOfferOutcome.NomineeIneligible))]
    [InlineData(Refusal.LockedNominee, nameof(OwnerOfferOutcome.NomineeIneligible))]
    public async Task Create_Refused_WritesNothing(Refusal refusal, string expected)
    {
        await using var database = await SeedAsync(installation: refusal switch
        {
            Refusal.Legacy => null,
            Refusal.SingleWorkspace => false,
            _ => true
        });
        var nominee = refusal switch
        {
            Refusal.Self => _operator,
            Refusal.UnknownNominee => Guid.NewGuid(),
            _ => _nominee
        };
        var at = _clock.GetUtcNow().UtcDateTime;
        await ExecuteAsync(database, refusal switch
        {
            Refusal.NotOperator => $"""DELETE FROM auth."UserRoles" WHERE "UserId" = '{_operator}'""",
            Refusal.LockedOperator => LockSql(_operator),
            Refusal.StaleStamp => $"""UPDATE auth."Users" SET "SecurityStamp" = 'rotated' WHERE "Id" = '{_operator}'""",
            Refusal.RevokedSession => $"""UPDATE auth."Sessions" SET "RevokedAt" = '{at:O}' WHERE "Id" = '{_sessionId}'""",
            Refusal.NoVerifiedSignIn => $"""UPDATE auth."Sessions" SET "VerifiedSignInAt" = NULL WHERE "Id" = '{_sessionId}'""",
            Refusal.OldVerifiedSignIn =>
                $"""UPDATE auth."Sessions" SET "VerifiedSignInAt" = '{at.AddMinutes(-15):O}' WHERE "Id" = '{_sessionId}'""",
            Refusal.UnverifiedNominee => $"""UPDATE auth."Users" SET "EmailConfirmed" = false WHERE "Id" = '{_nominee}'""",
            Refusal.InvitedNominee => $"""UPDATE auth."Users" SET "InvitedAt" = '{at:O}' WHERE "Id" = '{_nominee}'""",
            Refusal.LockedNominee => LockSql(_nominee),
            _ => "SELECT 1"
        });
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database);

        var result = await CreateAsync(db, nominee);

        Assert.Equal(new OwnerOfferResult(Enum.Parse<OwnerOfferOutcome>(expected)), result);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresTheory]
    [InlineData(nameof(WorkspaceStatus.Active))]
    [InlineData(nameof(WorkspaceStatus.Suspended))]
    public async Task Issue_NoRecoverableOwner_IssuesRecoveryOfferAndKeepsStatus(string statusName)
    {
        var status = Enum.Parse<WorkspaceStatus>(statusName);
        await using var database = await SeedAsync(installation: false);
        await ExecuteAsync(database, $"""UPDATE auth."Workspaces" SET "Status" = '{status}' WHERE "Id" = '{_default}'""");
        await RevokeOwnershipAsync(database, _owner);
        await using var db = Runtime(database);

        var result = await IssueAsync(db, _default, ExpectedOwnerOffer.None);

        Assert.Equal(OwnerOfferOutcome.Success, result.Outcome);
        await using var admin = Admin(database);
        var offer = await admin.Set<WorkspaceOwnerOffer>().SingleAsync();
        Assert.Equal((result.OfferId, _default, OwnerOfferKind.Recovery, "Default", _nominee),
            ((Guid?)offer.Id, offer.TenantId, offer.Kind, offer.WorkspaceName, offer.UserId));
        Assert.Equal(status, (await admin.Set<Workspace>().SingleAsync()).Status);
        Assert.Equal(1, await admin.Set<WorkspaceMembership>().CountAsync());
        Assert.Equal(AuditActions.AdminIssueWorkspaceOwnerOffer,
            (await admin.AuditEvents.SingleAsync(e => e.Id == offer.Id)).Action);
    }

    [PostgresFact]
    public async Task Issue_RecoverableOwnerExists_IsConflict()
    {
        await using var database = await SeedAsync();
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database);

        Assert.Equal(OwnerOfferOutcome.Conflict, (await IssueAsync(db, _default, ExpectedOwnerOffer.None)).Outcome);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Issue_NomineeSuspendedOrUnavailableOwner_HidesLocalStatusFromOperator(bool owner)
    {
        await using var database = await SeedAsync();
        await RevokeOwnershipAsync(database, _owner);
        if (owner)
        {
            // Unlocked again, so only the owner membership disqualifies the account.
            await RevokeOwnershipAsync(database, _nominee);
        }

        await ExecuteAsync(database, owner
            ? $"""UPDATE auth."WorkspaceMemberships" SET "UserId" = '{_nominee}' WHERE "Id" = '{_ownerMembershipId}'"""
            : $"""
              INSERT INTO auth."WorkspaceMemberships" ("TenantId", "Id", "UserId", "Owner", "Suspended")
              VALUES ('{_default}', '{Guid.NewGuid()}', '{_nominee}', false, true)
              """);
        await using var db = Runtime(database);
        var result = await IssueAsync(db, _default, ExpectedOwnerOffer.None);
        Assert.Equal(OwnerOfferOutcome.Success, result.Outcome);
        Assert.NotNull(result.OfferId);
        Assert.Empty(await Directory(db, _nominee).ListOwnerOffersAsync(CancellationToken.None));
        Assert.Equal(OwnerOfferOutcome.Success, (await CancelAsync(db, _default, result.OfferId.Value)).Outcome);
    }

    [PostgresFact]
    public async Task Issue_UnknownWorkspace_IsMissing()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        Assert.Equal(OwnerOfferOutcome.Missing, (await IssueAsync(db, Guid.NewGuid(), ExpectedOwnerOffer.None)).Outcome);
        Assert.Equal(OwnerOfferOutcome.Missing, (await CancelAsync(db, Guid.NewGuid(), Guid.NewGuid())).Outcome);
    }

    [PostgresFact]
    public async Task Reissue_DifferentRecipient_WithdrawsOriginalOfferInTheirActivity()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var first = await CreateAsync(db);
        var next = await Service(db).IssueOwnerOfferAsync(first.TenantId!.Value, _owner,
            ExpectedOwnerOffer.Exactly(first.OfferId!.Value));
        Assert.Equal(OwnerOfferOutcome.Success, next.Outcome);
        await using var admin = Admin(database);
        var cancel = await admin.AuditEvents.SingleAsync(e => e.Action == AuditActions.AdminCancelWorkspaceOwnerOffer);
        Assert.Equal(_nominee, cancel.TargetEntityId);
        Assert.Contains(first.OfferId.Value.ToString(), cancel.Metadata);
        Assert.Equal(_owner, (await admin.Set<WorkspaceOwnerOffer>().SingleAsync()).UserId);
    }

    [PostgresFact]
    public async Task Reissue_RequiresTheExactExpiredOffer_ThenReplacesItAndKeepsItsAudit()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var first = await CreateAsync(db);
        var tenantId = Assert.NotNull(first.TenantId);
        var oldOffer = Assert.NotNull(first.OfferId);
        _clock.Advance(TimeSpan.FromHours(73));
        var now = _clock.GetUtcNow().UtcDateTime;
        await ExecuteAsync(database, $"""
            UPDATE auth."Sessions" SET "CreatedAt" = '{now:O}', "VerifiedSignInAt" = '{now:O}'
            """);
        var before = await SnapshotAsync(database);

        Assert.Equal(OwnerOfferOutcome.Conflict, (await IssueAsync(db, tenantId, ExpectedOwnerOffer.None)).Outcome);
        Assert.Equal(OwnerOfferOutcome.Conflict,
            (await IssueAsync(db, tenantId, ExpectedOwnerOffer.Exactly(Guid.NewGuid()))).Outcome);
        Assert.Equal(before, await SnapshotAsync(database));

        var second = await IssueAsync(db, tenantId, ExpectedOwnerOffer.Exactly(oldOffer));

        Assert.Equal(OwnerOfferOutcome.Success, second.Outcome);
        Assert.Equal(OwnerOfferOutcome.Conflict,
            (await IssueAsync(db, tenantId, ExpectedOwnerOffer.Exactly(oldOffer))).Outcome);
        await using var admin = Admin(database);
        var offer = await admin.Set<WorkspaceOwnerOffer>().SingleAsync();
        Assert.Equal((second.OfferId, OwnerOfferKind.FirstOwner, NewName), ((Guid?)offer.Id, offer.Kind, offer.WorkspaceName));
        Assert.Equal(_clock.GetUtcNow().UtcDateTime.AddHours(72), offer.ExpiresAt);
        Assert.True(await admin.AuditEvents.AnyAsync(e => e.Id == oldOffer));
        var audit = await admin.AuditEvents.SingleAsync(e => e.Id == offer.Id);
        Assert.Equal(Json(new
        {
            tenantId,
            replacedOfferId = oldOffer,
            authorityScope = AuditAuthorityScopes.Platform
        }), Json(audit.Metadata));
        Assert.Equal(WorkspaceStatus.Pending, (await admin.Set<Workspace>().SingleAsync(w => w.Id == tenantId)).Status);
    }

    [PostgresFact]
    public async Task Issue_SinglePendingDefault_CanReplaceAnExpiredOrMissingFirstOffer()
    {
        await using var database = await SeedAsync(installation: false);
        await ExecuteAsync(database, $"""
            DELETE FROM auth."WorkspaceMemberships" WHERE "TenantId" = '{_default}';
            UPDATE auth."Workspaces" SET "Status" = 'Pending' WHERE "Id" = '{_default}';
            """);
        await using var db = Runtime(database);
        var result = await IssueAsync(db, _default, ExpectedOwnerOffer.None);
        Assert.Equal(OwnerOfferOutcome.Success, result.Outcome);
        await using var admin = Admin(database);
        Assert.Equal(OwnerOfferKind.FirstOwner, (await admin.Set<WorkspaceOwnerOffer>().SingleAsync()).Kind);
    }

    [PostgresFact]
    public async Task Reissue_PendingWorkspaceAfterMultipleDisabled_IsUnavailable()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var first = await CreateAsync(db);
        await ExecuteAsync(database, """UPDATE auth."WorkspaceInstallation" SET "Multiple" = false""");
        var before = await SnapshotAsync(database);

        var result = await IssueAsync(db, first.TenantId!.Value, ExpectedOwnerOffer.Exactly(first.OfferId!.Value));

        Assert.Equal(OwnerOfferOutcome.Unavailable, result.Outcome);
        Assert.Equal(before, await SnapshotAsync(database));
        Assert.Empty(await Directory(db, _nominee).ListOwnerOffersAsync(CancellationToken.None));
        Assert.Equal(OwnerOfferOutcome.Success, (await CancelAsync(db, first.TenantId.Value, first.OfferId.Value)).Outcome);
    }

    [PostgresFact]
    public async Task Cancel_ExactOffer_RemovesItAndAudits_ThenAnyRepeatConflicts()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var first = await CreateAsync(db);
        var tenantId = first.TenantId!.Value;
        var offerId = first.OfferId!.Value;

        Assert.Equal(OwnerOfferOutcome.Conflict, (await CancelAsync(db, tenantId, Guid.NewGuid())).Outcome);
        Assert.Equal(new OwnerOfferResult(OwnerOfferOutcome.Success, tenantId, offerId),
            await CancelAsync(db, tenantId, offerId));
        Assert.Equal(OwnerOfferOutcome.Conflict, (await CancelAsync(db, tenantId, offerId)).Outcome);

        await using var admin = Admin(database);
        Assert.False(await admin.Set<WorkspaceOwnerOffer>().AnyAsync());
        Assert.True(await admin.AuditEvents.AnyAsync(e => e.Id == offerId));
        var cancel = await admin.AuditEvents.SingleAsync(e => e.Action == AuditActions.AdminCancelWorkspaceOwnerOffer);
        Assert.Equal(((Guid?)_operator, (Guid?)_nominee), (cancel.UserId, cancel.TargetEntityId));
        Assert.Equal(Json(new { tenantId, offerId, authorityScope = AuditAuthorityScopes.Platform }), Json(cancel.Metadata));
        Assert.Equal(WorkspaceStatus.Pending, (await admin.Set<Workspace>().SingleAsync(w => w.Id == tenantId)).Status);
    }

    [PostgresFact]
    public async Task Cancel_LegacyInstallation_IsUnavailable()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var first = await CreateAsync(db);
        await ExecuteAsync(database, """DELETE FROM auth."WorkspaceInstallation" """);
        var before = await SnapshotAsync(database);

        Assert.Equal(OwnerOfferOutcome.Unavailable,
            (await CancelAsync(db, first.TenantId!.Value, first.OfferId!.Value)).Outcome);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    /// <summary>
    /// The change holds the account or session row the decision locks first, so the decision is observed waiting and
    /// must decide from the committed result.
    /// </summary>
    [PostgresTheory]
    [InlineData(Race.OperatorLocked, nameof(OwnerOfferOutcome.Unauthenticated), "auth.\"Users\"")]
    [InlineData(Race.OperatorDemoted, nameof(OwnerOfferOutcome.Forbidden), "auth.\"Users\"")]
    [InlineData(Race.NomineeLocked, nameof(OwnerOfferOutcome.NomineeIneligible), "auth.\"Users\"")]
    [InlineData(Race.SessionRevoked, nameof(OwnerOfferOutcome.Unauthenticated), "auth.\"Sessions\"")]
    public async Task Create_ChangeCommittedWhileWaiting_DecidesFromCommittedState(Race race, string expected,
        string lockedTable)
    {
        await using var database = await SeedAsync();
        var lockOperator = LockSql(_operator);
        var lockNominee = LockSql(_nominee);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync(race switch
        {
            Race.OperatorLocked => lockOperator,
            // Role removal rotates the account's concurrency stamp, which takes the account row.
            Race.OperatorDemoted => $"""
                UPDATE auth."Users" SET "ConcurrencyStamp" = 'demoted' WHERE "Id" = '{_operator}';
                DELETE FROM auth."UserRoles" WHERE "UserId" = '{_operator}'
                """,
            Race.NomineeLocked => lockNominee,
            Race.SessionRevoked => $"""
                UPDATE auth."Sessions" SET "RevokedAt" = '{_clock.GetUtcNow().UtcDateTime:O}' WHERE "Id" = '{_sessionId}'
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(race))
        });
        await using var db = Runtime(database);

        var create = CreateAsync(db);
        var waiting = await WaitUntilRuntimeBlocksAsync(database);
        Assert.False(create.IsCompleted);
        Assert.Contains(lockedTable, waiting, StringComparison.Ordinal);
        await blocker.CommitAsync();

        Assert.Equal(Enum.Parse<OwnerOfferOutcome>(expected), (await create.WaitAsync(Timeout)).Outcome);
        await using var admin = Admin(database);
        Assert.False(await admin.Set<WorkspaceOwnerOffer>().AnyAsync());
        Assert.Equal(1, await admin.Set<Workspace>().CountAsync());
    }

    /// <summary>
    /// The change holds the workspace row, so the decision waits after its account and session locks and must judge
    /// its expected offer and the owners from the committed result.
    /// </summary>
    [PostgresTheory]
    [InlineData(WorkspaceRace.OfferReplaced)]
    [InlineData(WorkspaceRace.OfferCancelled)]
    [InlineData(WorkspaceRace.OwnerReapproved)]
    public async Task IssueOrCancel_ChangeCommittedWhileWaitingOnWorkspace_IsConflict(WorkspaceRace race)
    {
        await using var database = await SeedAsync();
        var lockId = await RevokeOwnershipAsync(database, _owner);
        var tenantId = _default;
        Guid? oldOffer = null;
        if (race != WorkspaceRace.OwnerReapproved)
        {
            await using var setup = Runtime(database);
            var created = await CreateAsync(setup);
            tenantId = created.TenantId!.Value;
            oldOffer = created.OfferId;
        }

        var replacement = Guid.NewGuid();
        var at = _clock.GetUtcNow().UtcDateTime;
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{tenantId}' FOR UPDATE""");
        await blocker.ExecuteAsync(race switch
        {
            WorkspaceRace.OfferReplaced => $"""
                DELETE FROM auth."WorkspaceOwnerOffers" WHERE "TenantId" = '{tenantId}';
                INSERT INTO audit."AuditEvents" ("Id", "Action", "UserId", "CreatedAt")
                VALUES ('{replacement}', 'AdminIssueWorkspaceOwnerOffer', '{_operator}', '{at:O}');
                INSERT INTO auth."WorkspaceOwnerOffers"
                    ("TenantId", "Id", "UserId", "ExpectedRevocationId", "WorkspaceName", "Kind", "ExpiresAt")
                VALUES ('{tenantId}', '{replacement}', '{_nominee}', NULL, 'Other', 'FirstOwner', '{at.AddHours(1):O}')
                """,
            WorkspaceRace.OfferCancelled => $"""DELETE FROM auth."WorkspaceOwnerOffers" WHERE "TenantId" = '{tenantId}'""",
            WorkspaceRace.OwnerReapproved => $"""
                UPDATE auth."WorkspaceMemberships" SET "OwnerApprovedAfterLockId" = '{lockId}'
                WHERE "Id" = '{_ownerMembershipId}'
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(race))
        });
        await using var db = Runtime(database);

        var decision = race == WorkspaceRace.OfferCancelled
            ? CancelAsync(db, tenantId, oldOffer!.Value)
            : IssueAsync(db, tenantId, oldOffer is { } old ? ExpectedOwnerOffer.Exactly(old) : ExpectedOwnerOffer.None);
        var waiting = await WaitUntilRuntimeBlocksAsync(database);
        Assert.False(decision.IsCompleted);
        Assert.Contains("auth.\"Workspaces\"", waiting, StringComparison.Ordinal);
        await blocker.CommitAsync();

        Assert.Equal(new OwnerOfferResult(OwnerOfferOutcome.Conflict), await decision.WaitAsync(Timeout));
        await using var admin = Admin(database);
        Assert.Equal(race == WorkspaceRace.OfferReplaced ? [replacement] : Array.Empty<Guid>(),
            await admin.Set<WorkspaceOwnerOffer>().Select(o => o.Id).ToArrayAsync());
        Assert.False(await admin.AuditEvents.AnyAsync(e => e.Action == AuditActions.AdminCancelWorkspaceOwnerOffer
            || (e.Action == AuditActions.AdminIssueWorkspaceOwnerOffer && e.Id != replacement)));
    }

    [PostgresFact]
    public async Task Issue_WorkspaceHeldPastTimeout_IsBusyAndRollsBack()
    {
        await using var database = await SeedAsync();
        await RevokeOwnershipAsync(database, _owner);
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database, reuseScope: true);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{_default}' FOR UPDATE""");

        var watch = Stopwatch.StartNew();
        var result = await IssueAsync(db, _default, ExpectedOwnerOffer.None).WaitAsync(Timeout);

        Assert.Equal(OwnerOfferOutcome.Busy, result.Outcome);
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(WorkspaceWriteTransaction.LockTimeoutMilliseconds - 100),
            TimeSpan.FromMilliseconds(WorkspaceWriteTransaction.LockTimeoutMilliseconds * 2 - 500));
        // The account and session locks taken before the wait were released by the rollback.
        await blocker.ExecuteAsync($"""
            SELECT 1 FROM auth."Users" WHERE "Id" IN ('{_operator}', '{_nominee}') FOR UPDATE NOWAIT;
            SELECT 1 FROM auth."Sessions" WHERE "Id" = '{_sessionId}' FOR UPDATE NOWAIT
            """);
        await blocker.CommitAsync();
        Assert.Equal(0, await db.Set<Workspace>().CountAsync());
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Create_CommitFails_IsNeverRepeated()
    {
        await using var database = await SeedAsync();
        var before = await SnapshotAsync(database);
        var commit = new FailCommit();
        await using var db = Runtime(database, commit: commit);

        var error = await Assert.ThrowsAsync<WorkspaceWriteOutcomeUnknownException>(() => CreateAsync(db));

        Assert.IsType<PostgresException>(error.InnerException);
        Assert.Equal(1, commit.Commits);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Create_TransientFailureThenDemotion_RetryRevalidatesAndRejects()
    {
        await using var database = await SeedAsync();
        var before = await SnapshotAsync(database);
        var interceptor = new FailFirstInsertThenApply(() => ExecuteAsync(database,
            $"""DELETE FROM auth."UserRoles" WHERE "UserId" = '{_operator}'"""));
        await using var db = Runtime(database, interceptor: interceptor);

        Assert.Equal(OwnerOfferOutcome.Forbidden, (await CreateAsync(db).WaitAsync(Timeout)).Outcome);
        Assert.Equal(1, interceptor.Inserts);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    /// <summary>The stored JSON object's members, sorted, since the column does not keep key order.</summary>
    private static string[] Json(object? value)
    {
        using var document = JsonDocument.Parse(value as string ?? JsonSerializer.Serialize(value));
        return document.RootElement.EnumerateObject().Select(p => p.Name + "=" + p.Value.GetString())
            .Order(StringComparer.Ordinal).ToArray();
    }

    private Task<OwnerOfferResult> CreateAsync(MyProjectDbContext db, Guid? nominee = null) =>
        Service(db).CreatePendingWorkspaceAsync(NewName, nominee ?? _nominee);

    private Task<OwnerOfferResult> IssueAsync(MyProjectDbContext db, Guid tenantId, ExpectedOwnerOffer expected) =>
        Service(db).IssueOwnerOfferAsync(tenantId, _nominee, expected);

    private Task<OwnerOfferResult> CancelAsync(MyProjectDbContext db, Guid tenantId, Guid offerId) =>
        Service(db).CancelOwnerOfferAsync(tenantId, offerId);

    private WorkspaceProvisioningService Service(MyProjectDbContext db)
    {
        var http = new DefaultHttpContext();
        http.Features.Set(new ValidatedSession(_operator, _sessionId, HashHelper.Sha256(Stamp)));
        return new WorkspaceProvisioningService(db, new PlatformOperatorGuard(db), _clock,
            new HttpContextAccessor { HttpContext = http });
    }

    private WorkspaceDirectory Directory(MyProjectDbContext db, Guid accountId)
    {
        var user = Substitute.For<IUserContext>();
        user.AuthenticatedUserId.Returns(accountId);
        return new WorkspaceDirectory(db, user, _clock, new HttpContextAccessor());
    }

    /// <summary>Returns SQL that administratively locks an account the way account administration does.</summary>
    private string LockSql(Guid userId)
    {
        var lockId = Guid.NewGuid();
        return $"""
            SELECT 1 FROM auth."Users" WHERE "Id" = '{userId}' FOR UPDATE;
            INSERT INTO audit."AuditEvents" ("Id", "Action", "UserId", "TargetEntityType", "TargetEntityId", "CreatedAt")
            VALUES ('{lockId}', 'AdminLockUser', '{_owner}', 'User', '{userId}', '{_clock.GetUtcNow().UtcDateTime:O}');
            INSERT INTO auth."AdministrativeLocks" ("UserId", "LockId") VALUES ('{userId}', '{lockId}');
            INSERT INTO auth."OwnershipRevocations" ("UserId", "LockId") VALUES ('{userId}', '{lockId}');
            """;
    }

    /// <summary>Records a past, already released lock: ownership stays revoked until a new approval.</summary>
    private async Task<Guid> RevokeOwnershipAsync(PostgresRestrictedRoleDatabase database, Guid userId)
    {
        var lockId = Guid.NewGuid();
        await ExecuteAsync(database, $"""
            INSERT INTO audit."AuditEvents" ("Id", "Action", "UserId", "TargetEntityType", "TargetEntityId", "CreatedAt")
            VALUES ('{lockId}', 'AdminLockUser', '{_owner}', 'User', '{userId}', '{_clock.GetUtcNow().UtcDateTime:O}');
            INSERT INTO auth."OwnershipRevocations" ("UserId", "LockId") VALUES ('{userId}', '{lockId}');
            """);
        return lockId;
    }

    /// <summary>
    /// The operator holds a platform operator role and a session verified a minute ago. The nominee is a verified
    /// account without memberships. The default workspace is active and owned by a recoverable owner.
    /// </summary>
    /// <param name="installation">The installation's multiple workspace mode, or <c>null</c> for legacy (no record).</param>
    private async Task<PostgresRestrictedRoleDatabase> SeedAsync(bool? installation = true)
    {
        var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        try
        {
            await using var db = Admin(database);
            var now = _clock.GetUtcNow().UtcDateTime;
            db.AddRange(
                new ApplicationUser { Id = _operator, UserName = "operator", EmailConfirmed = true, SecurityStamp = Stamp },
                new ApplicationUser { Id = _nominee, UserName = "nominee", EmailConfirmed = true, SecurityStamp = "nominee" },
                new ApplicationUser { Id = _owner, UserName = "owner", EmailConfirmed = true, SecurityStamp = "owner" },
                new UserSession
                {
                    Id = _sessionId,
                    UserId = _operator,
                    CreatedAt = now.AddMinutes(-1),
                    ExpiresAt = now.AddDays(7),
                    IsPersistent = false,
                    VerifiedSignInAt = now.AddMinutes(-1)
                },
                new Workspace { Id = _default, Name = "Default", Status = WorkspaceStatus.Active },
                new WorkspaceMembership { TenantId = _default, Id = _ownerMembershipId, UserId = _owner, IsOwner = true });
            TestRoles.AddOperatorRole(db, _operator);
            await db.SaveChangesAsync();
            if (installation is { } multiple)
            {
                db.Add(new WorkspaceInstallation { DefaultWorkspaceId = _default, Multiple = multiple });
                await db.SaveChangesAsync();
            }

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

    // Retrying like production, on one pooled runtime connection.
    private static MyProjectDbContext Runtime(PostgresRestrictedRoleDatabase database, bool reuseScope = false,
        IInterceptor? interceptor = null, IInterceptor? commit = null)
    {
        var runtime = database.CreateRuntimeDataSource(o => o.NoResetOnClose = reuseScope);
        var options = new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(runtime, npgsql => npgsql.EnableRetryOnFailure());
        foreach (var added in new[] { interceptor, commit }.OfType<IInterceptor>())
        {
            options.AddInterceptors(added);
        }
        return new MyProjectDbContext(options.Options);
    }

    private static async Task ExecuteAsync(PostgresRestrictedRoleDatabase database, string sql)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Every row a decision can write, as committed.</summary>
    private static async Task<string> SnapshotAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var db = Admin(database);
        var workspaces = await db.Set<Workspace>().OrderBy(w => w.Id).Select(w => w.Id + w.Name + w.Status).ToListAsync();
        var offers = await db.Set<WorkspaceOwnerOffer>().OrderBy(o => o.Id).Select(o => o.Id + ":" + o.UserId).ToListAsync();
        var members = await db.Set<WorkspaceMembership>().OrderBy(m => m.Id)
            .Select(m => m.Id + ":" + m.UserId + m.IsOwner + m.IsSuspended).ToListAsync();
        var audit = await db.AuditEvents.OrderBy(e => e.Id).Select(e => e.Id + e.Action).ToListAsync();
        return string.Join("|", workspaces.Concat(offers).Concat(members).Concat(audit));
    }

    /// <summary>Waits until the runtime login waits on a lock and returns the waiting statement.</summary>
    private static async Task<string> WaitUntilRuntimeBlocksAsync(PostgresRestrictedRoleDatabase database)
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
            if (await command.ExecuteScalarAsync() is string query)
            {
                return query;
            }

            await Task.Delay(25);
        }

        Assert.Fail("The decision never waited for the held lock.");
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
    /// Fails the first insert of the decision as transient, then applies a change from another connection before the
    /// retry issues its first statement, while the failed attempt holds no locks.
    /// </summary>
    private sealed class FailFirstInsertThenApply(Func<Task> change) : DbCommandInterceptor
    {
        private Func<Task>? _pending;

        public int Inserts { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await ApplyPendingAsync();
            if (command.CommandText.Contains("INSERT INTO audit.\"AuditEvents\"", StringComparison.Ordinal) && ++Inserts == 1)
            {
                _pending = change;
                throw new PostgresException("Retry the decision", "ERROR", "ERROR", PostgresErrorCodes.SerializationFailure);
            }

            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await ApplyPendingAsync();
            return result;
        }

        private async Task ApplyPendingAsync()
        {
            if (_pending is { } pending)
            {
                _pending = null;
                await pending();
            }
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
