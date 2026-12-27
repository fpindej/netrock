using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MyProject.Application.Features.Audit;
using MyProject.Application.Tenancy;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Tenancy.Directory;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// Operator suspension and resumption: only the exact status moves, with its platform audit event in the same commit,
/// and only in the one workspace the operator chose.
/// </summary>
public sealed partial class WorkspaceProvisioningPostgresTests
{
    public enum LifecycleRefusal
    {
        Legacy,
        OutOfMode,
        NotOperator,
        LockedOperator,
        StaleStamp,
        RevokedSession,
        NoVerifiedSignIn,
        OldVerifiedSignIn
    }

    private readonly Guid _other = Guid.NewGuid();
    private readonly Guid _otherMembershipId = Guid.NewGuid();
    private readonly Guid _ownerSessionId = Guid.NewGuid();
    private readonly Guid _nomineeSessionId = Guid.NewGuid();

    [PostgresFact]
    public async Task SuspendThenResume_MovesOnlyTheChosenWorkspaceAndAuditsEachDecision()
    {
        await using var database = await SeedLifecycleAsync();
        await using var db = Runtime(database);
        var memberships = await MembershipsAsync(database);

        Assert.Equal(new OwnerOfferResult(OwnerOfferOutcome.Success, _default), await Service(db).SuspendWorkspaceAsync(_default));

        Assert.Equal((WorkspaceStatus.Suspended, WorkspaceStatus.Active), await StatusesAsync(database));
        await using (var reader = Runtime(database))
        {
            Assert.Null(await reader.ReadWorkspaceAuthorityAsync(_owner, TenantScope.ForTenant(_default)));
            Assert.NotNull(await reader.ReadWorkspaceAuthorityAsync(_nominee, TenantScope.ForTenant(_other)));
            Assert.Null(await reader.ReadWorkspaceAuthorityAsync(_operator, TenantScope.ForTenant(_default)));
        }

        var afterSuspend = await SnapshotAsync(database);
        Assert.Equal(OwnerOfferOutcome.Conflict, (await Service(db).SuspendWorkspaceAsync(_default)).Outcome);
        Assert.Equal(afterSuspend, await SnapshotAsync(database));

        Assert.Equal(new OwnerOfferResult(OwnerOfferOutcome.Success, _default), await Service(db).ResumeWorkspaceAsync(_default));

        Assert.Equal((WorkspaceStatus.Active, WorkspaceStatus.Active), await StatusesAsync(database));
        var afterResume = await SnapshotAsync(database);
        Assert.Equal(OwnerOfferOutcome.Conflict, (await Service(db).ResumeWorkspaceAsync(_default)).Outcome);
        Assert.Equal(afterResume, await SnapshotAsync(database));
        Assert.Equal(memberships, await MembershipsAsync(database));
        await using (var reader = Runtime(database))
        {
            Assert.NotNull(await reader.ReadWorkspaceAuthorityAsync(_owner, TenantScope.ForTenant(_default)));
            Assert.Null(await reader.ReadWorkspaceAuthorityAsync(_operator, TenantScope.ForTenant(_default)));
        }

        await using var admin = Admin(database);
        var events = await admin.AuditEvents.Where(e => e.Action == AuditActions.AdminSuspendWorkspace
            || e.Action == AuditActions.AdminResumeWorkspace).OrderBy(e => e.Action).ToListAsync();
        Assert.Equal([AuditActions.AdminResumeWorkspace, AuditActions.AdminSuspendWorkspace], events.Select(e => e.Action));
        Assert.All(events, e => Assert.Equal(((Guid?)_operator, (string?)null, (Guid?)null),
            (e.UserId, e.TargetEntityType, e.TargetEntityId)));
        Assert.Equal(Json(new
        {
            tenantId = _default,
            previousStatus = "Active",
            status = "Suspended",
            authorityScope = AuditAuthorityScopes.Platform
        }), Json(events[1].Metadata));
        Assert.Equal(Json(new
        {
            tenantId = _default,
            previousStatus = "Suspended",
            status = "Active",
            authorityScope = AuditAuthorityScopes.Platform
        }), Json(events[0].Metadata));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuspendOrResume_PendingWorkspace_IsConflictAndNeverActivates(bool suspend)
    {
        await using var database = await SeedLifecycleAsync();
        await using var db = Runtime(database);
        var created = await CreateAsync(db);
        var tenantId = created.TenantId!.Value;
        var before = await SnapshotAsync(database);

        var result = suspend
            ? await Service(db).SuspendWorkspaceAsync(tenantId)
            : await Service(db).ResumeWorkspaceAsync(tenantId);

        Assert.Equal(new OwnerOfferResult(OwnerOfferOutcome.Conflict), result);
        Assert.Equal(before, await SnapshotAsync(database));
        await using var admin = Admin(database);
        Assert.Equal(WorkspaceStatus.Pending, (await admin.Set<Workspace>().SingleAsync(w => w.Id == tenantId)).Status);
    }

    /// <summary>
    /// A suspension and an ownership freeze are independent. Resumption lifts only the suspension, so a frozen
    /// workspace stays closed and its outstanding recovery offer, owner and approval rows are untouched.
    /// </summary>
    [PostgresFact]
    public async Task Resume_FrozenWorkspace_LiftsOnlyTheSuspension()
    {
        await using var database = await SeedLifecycleAsync(defaultStatus: WorkspaceStatus.Suspended);
        await RevokeOwnershipAsync(database, _owner);
        await using var db = Runtime(database);
        var offer = await IssueAsync(db, _default, ExpectedOwnerOffer.None);
        Assert.Equal(OwnerOfferOutcome.Success, offer.Outcome);
        var memberships = await MembershipsAsync(database);
        var offers = await OffersAsync(database);

        Assert.Equal(OwnerOfferOutcome.Success, (await Service(db).ResumeWorkspaceAsync(_default)).Outcome);

        Assert.Equal(memberships, await MembershipsAsync(database));
        Assert.Equal(offers, await OffersAsync(database));
        await using var reader = Runtime(database);
        Assert.Null(await reader.ReadWorkspaceAuthorityAsync(_owner, TenantScope.ForTenant(_default)));
        Assert.Null(await reader.ReadWorkspaceAuthorityAsync(_nominee, TenantScope.ForTenant(_default)));
    }

    [PostgresFact]
    public async Task SuspendOrResume_UnknownWorkspace_IsMissing()
    {
        await using var database = await SeedLifecycleAsync();
        await using var db = Runtime(database);
        var before = await SnapshotAsync(database);

        Assert.Equal(OwnerOfferOutcome.Missing, (await Service(db).SuspendWorkspaceAsync(Guid.NewGuid())).Outcome);
        Assert.Equal(OwnerOfferOutcome.Missing, (await Service(db).ResumeWorkspaceAsync(Guid.NewGuid())).Outcome);
        Assert.Equal(OwnerOfferOutcome.Missing, (await Service(db).SuspendWorkspaceAsync(Guid.Empty)).Outcome);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Suspend_SingleWorkspaceDefault_IsAllowed()
    {
        await using var database = await SeedLifecycleAsync(multiple: false);
        await using var db = Runtime(database);

        Assert.Equal(OwnerOfferOutcome.Success, (await Service(db).SuspendWorkspaceAsync(_default)).Outcome);
        Assert.Equal((WorkspaceStatus.Suspended, WorkspaceStatus.Active), await StatusesAsync(database));
    }

    [PostgresTheory]
    [InlineData(LifecycleRefusal.Legacy, nameof(OwnerOfferOutcome.Unavailable))]
    [InlineData(LifecycleRefusal.OutOfMode, nameof(OwnerOfferOutcome.Unavailable))]
    [InlineData(LifecycleRefusal.NotOperator, nameof(OwnerOfferOutcome.Forbidden))]
    [InlineData(LifecycleRefusal.LockedOperator, nameof(OwnerOfferOutcome.Unauthenticated))]
    [InlineData(LifecycleRefusal.StaleStamp, nameof(OwnerOfferOutcome.Unauthenticated))]
    [InlineData(LifecycleRefusal.RevokedSession, nameof(OwnerOfferOutcome.Unauthenticated))]
    [InlineData(LifecycleRefusal.NoVerifiedSignIn, nameof(OwnerOfferOutcome.ReauthenticationRequired))]
    [InlineData(LifecycleRefusal.OldVerifiedSignIn, nameof(OwnerOfferOutcome.ReauthenticationRequired))]
    public async Task SuspendOrResume_Refused_WritesNothing(LifecycleRefusal refusal, string expected)
    {
        await using var database = await SeedLifecycleAsync(multiple: refusal switch
        {
            LifecycleRefusal.Legacy => null,
            LifecycleRefusal.OutOfMode => false,
            _ => true
        }, otherStatus: WorkspaceStatus.Suspended);
        var at = _clock.GetUtcNow().UtcDateTime;
        await ExecuteAsync(database, refusal switch
        {
            LifecycleRefusal.NotOperator => $"""DELETE FROM auth."UserRoles" WHERE "UserId" = '{_operator}'""",
            LifecycleRefusal.LockedOperator => LockSql(_operator),
            LifecycleRefusal.StaleStamp => $"""UPDATE auth."Users" SET "SecurityStamp" = 'rotated' WHERE "Id" = '{_operator}'""",
            LifecycleRefusal.RevokedSession => $"""UPDATE auth."Sessions" SET "RevokedAt" = '{at:O}' WHERE "Id" = '{_sessionId}'""",
            LifecycleRefusal.NoVerifiedSignIn => $"""UPDATE auth."Sessions" SET "VerifiedSignInAt" = NULL WHERE "Id" = '{_sessionId}'""",
            LifecycleRefusal.OldVerifiedSignIn =>
                $"""UPDATE auth."Sessions" SET "VerifiedSignInAt" = '{at.AddMinutes(-15):O}' WHERE "Id" = '{_sessionId}'""",
            _ => "SELECT 1"
        });
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database);
        var outcome = Enum.Parse<OwnerOfferOutcome>(expected);

        // The other workspace is outside the single-workspace mode, so it is the target in every case.
        Assert.Equal(new OwnerOfferResult(outcome), await Service(db).ResumeWorkspaceAsync(_other));
        Assert.Equal(before, await SnapshotAsync(database));
        await ExecuteAsync(database, $"""UPDATE auth."Workspaces" SET "Status" = 'Active' WHERE "Id" = '{_other}'""");
        var active = await SnapshotAsync(database);
        Assert.Equal(new OwnerOfferResult(outcome), await Service(db).SuspendWorkspaceAsync(_other));

        Assert.Equal(active, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Suspend_AuditInsertFails_RollsBackTheStatus()
    {
        await using var database = await SeedLifecycleAsync();
        await ExecuteAsync(database, """
            CREATE FUNCTION audit.refuse_lifecycle() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW."Action" IN ('AdminSuspendWorkspace', 'AdminResumeWorkspace') THEN
                    RAISE EXCEPTION 'audit unavailable';
                END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER refuse_lifecycle BEFORE INSERT ON audit."AuditEvents"
                FOR EACH ROW EXECUTE FUNCTION audit.refuse_lifecycle();
            """);
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database);

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => Service(db).SuspendWorkspaceAsync(_default));

        Assert.Equal(PostgresErrorCodes.RaiseException, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        Assert.Equal(before, await SnapshotAsync(database));
        Assert.Equal((WorkspaceStatus.Active, WorkspaceStatus.Active), await StatusesAsync(database));
        await using var reader = Runtime(database);
        Assert.NotNull(await reader.ReadWorkspaceAuthorityAsync(_owner, TenantScope.ForTenant(_default)));
    }

    [PostgresFact]
    public async Task Suspend_CommitFails_IsNeverRepeated()
    {
        await using var database = await SeedLifecycleAsync();
        var before = await SnapshotAsync(database);
        var commit = new FailCommit();
        await using var db = Runtime(database, commit: commit);

        var error = await Assert.ThrowsAsync<WorkspaceWriteOutcomeUnknownException>(
            () => Service(db).SuspendWorkspaceAsync(_default));

        Assert.IsType<PostgresException>(error.InnerException);
        Assert.Equal(1, commit.Commits);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Suspend_TransientFailureThenDemotion_RetryRevalidatesAndRejects()
    {
        await using var database = await SeedLifecycleAsync();
        var before = await SnapshotAsync(database);
        var interceptor = new FailFirstInsertThenApply(() => ExecuteAsync(database,
            $"""DELETE FROM auth."UserRoles" WHERE "UserId" = '{_operator}'"""));
        await using var db = Runtime(database, interceptor: interceptor);

        Assert.Equal(OwnerOfferOutcome.Forbidden, (await Service(db).SuspendWorkspaceAsync(_default).WaitAsync(Timeout)).Outcome);
        Assert.Equal(1, interceptor.Inserts);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    /// <summary>
    /// A change holding one workspace delays a decision about that workspace only. A member write in the other
    /// workspace completes meanwhile, and the waiting decision judges the committed status.
    /// </summary>
    [PostgresFact]
    public async Task Suspend_WorkspaceChangedWhileWaiting_IsConflict_AndOtherWorkspaceIsNotBlocked()
    {
        await using var database = await SeedLifecycleAsync();
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""
            SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{_default}' FOR UPDATE;
            UPDATE auth."Workspaces" SET "Status" = 'Suspended' WHERE "Id" = '{_default}'
            """);
        await using var db = Runtime(database);
        await using var memberDb = Runtime(database);

        var waiting = Service(db).SuspendWorkspaceAsync(_default);
        Assert.Contains("auth.\"Workspaces\"", await WaitUntilRuntimeBlocksAsync(database), StringComparison.Ordinal);
        var write = await memberDb.ExecuteWorkspaceWriteAsync(_other, _otherMembershipId,
            new ValidatedSession(_nominee, _nomineeSessionId, HashHelper.Sha256("nominee")), _clock,
            authority => authority.IsOwner, async ct => await memberDb.Set<Workspace>().Where(w => w.Id == _other)
                .ExecuteUpdateAsync(setters => setters.SetProperty(w => w.Name, "Renamed"), ct) == 1,
            CancellationToken.None).WaitAsync(Timeout);
        Assert.Equal(WorkspaceWriteOutcome.Success, write);
        Assert.False(waiting.IsCompleted);
        await blocker.CommitAsync();

        Assert.Equal(new OwnerOfferResult(OwnerOfferOutcome.Conflict), await waiting.WaitAsync(Timeout));
        await using var admin = Admin(database);
        Assert.False(await admin.AuditEvents.AnyAsync(e => e.Action == AuditActions.AdminSuspendWorkspace));
        Assert.Equal("Renamed", (await admin.Set<Workspace>().SingleAsync(w => w.Id == _other)).Name);
    }

    [PostgresFact]
    public async Task Suspend_WorkspaceHeldPastTimeout_IsBusyAndRollsBack()
    {
        await using var database = await SeedLifecycleAsync();
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database, reuseScope: true);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{_default}' FOR UPDATE""");

        var watch = Stopwatch.StartNew();
        var result = await Service(db).SuspendWorkspaceAsync(_default).WaitAsync(Timeout);

        Assert.Equal(new OwnerOfferResult(OwnerOfferOutcome.Busy), result);
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(WorkspaceWriteTransaction.LockTimeoutMilliseconds - 100),
            TimeSpan.FromMilliseconds(WorkspaceWriteTransaction.LockTimeoutMilliseconds * 2 - 500));
        await blocker.ExecuteAsync($"""
            SELECT 1 FROM auth."Users" WHERE "Id" = '{_operator}' FOR UPDATE NOWAIT;
            SELECT 1 FROM auth."Sessions" WHERE "Id" = '{_sessionId}' FOR UPDATE NOWAIT
            """);
        await blocker.CommitAsync();
        // The pooled connection kept no workspace scope.
        Assert.Equal(0, await db.Set<Workspace>().CountAsync());
        Assert.Equal(before, await SnapshotAsync(database));
    }

    /// <summary>An owner's write in progress holds the workspace, so the suspension waits and is ordered after it.</summary>
    [PostgresFact]
    public async Task Suspend_WhileMemberWriteInProgress_WaitsThenCommitsAfterIt()
    {
        await using var database = await SeedLifecycleAsync();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var memberDb = Runtime(database);
        var write = memberDb.ExecuteWorkspaceWriteAsync(_default, _ownerMembershipId, OwnerSession(), _clock,
            authority => authority.IsOwner, async ct =>
            {
                await memberDb.Set<Workspace>().Where(w => w.Id == _default)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(w => w.Name, "Renamed"), ct);
                held.SetResult();
                await release.Task;
                return true;
            }, CancellationToken.None);
        await held.Task.WaitAsync(Timeout);
        await using var db = Runtime(database);

        var suspend = Service(db).SuspendWorkspaceAsync(_default);
        Assert.Contains("auth.\"Workspaces\"", await WaitUntilRuntimeBlocksAsync(database), StringComparison.Ordinal);
        Assert.False(suspend.IsCompleted);
        release.SetResult();

        Assert.Equal(WorkspaceWriteOutcome.Success, await write.WaitAsync(Timeout));
        Assert.Equal(OwnerOfferOutcome.Success, (await suspend.WaitAsync(Timeout)).Outcome);
        await using var admin = Admin(database);
        var workspace = await admin.Set<Workspace>().SingleAsync(w => w.Id == _default);
        Assert.Equal(("Renamed", WorkspaceStatus.Suspended), (workspace.Name, workspace.Status));
    }

    /// <summary>A suspension in progress holds the workspace, so a member write waits and then finds it closed.</summary>
    [PostgresFact]
    public async Task MemberWrite_WhileSuspensionInProgress_WaitsThenWritesNothing()
    {
        await using var database = await SeedLifecycleAsync();
        var pause = new PauseOnAuditInsert();
        await using var db = Runtime(database, interceptor: pause);
        var suspend = Service(db).SuspendWorkspaceAsync(_default);
        await pause.Entered.Task.WaitAsync(Timeout);
        await using var memberDb = Runtime(database);
        var wrote = false;

        var write = memberDb.ExecuteWorkspaceWriteAsync(_default, _ownerMembershipId, OwnerSession(), _clock,
            authority => authority.IsOwner, _ =>
            {
                wrote = true;
                return Task.FromResult(true);
            }, CancellationToken.None);
        Assert.Contains("auth.\"Workspaces\"", await WaitUntilRuntimeBlocksAsync(database), StringComparison.Ordinal);
        Assert.False(write.IsCompleted);
        pause.Release.SetResult();

        Assert.Equal(OwnerOfferOutcome.Success, (await suspend.WaitAsync(Timeout)).Outcome);
        Assert.Equal(WorkspaceWriteOutcome.Missing, await write.WaitAsync(Timeout));
        Assert.False(wrote);
        Assert.Equal((WorkspaceStatus.Suspended, WorkspaceStatus.Active), await StatusesAsync(database));
    }

    /// <summary>
    /// The seed of <see cref="SeedAsync"/> plus a second workspace owned by the nominee, and live sessions for both
    /// owners.
    /// </summary>
    /// <param name="multiple">The installation's multiple workspace mode, or <c>null</c> for legacy (no record).</param>
    /// <param name="defaultStatus">Status of the default workspace.</param>
    /// <param name="otherStatus">Status of the second workspace.</param>
    private async Task<PostgresRestrictedRoleDatabase> SeedLifecycleAsync(bool? multiple = true,
        WorkspaceStatus defaultStatus = WorkspaceStatus.Active, WorkspaceStatus otherStatus = WorkspaceStatus.Active)
    {
        var database = await SeedAsync(multiple);
        try
        {
            await using var db = Admin(database);
            var now = _clock.GetUtcNow().UtcDateTime;
            db.AddRange(
                new Workspace { Id = _other, Name = "Other", Status = otherStatus },
                new WorkspaceMembership { TenantId = _other, Id = _otherMembershipId, UserId = _nominee, IsOwner = true },
                new UserSession
                {
                    Id = _ownerSessionId,
                    UserId = _owner,
                    CreatedAt = now.AddMinutes(-1),
                    ExpiresAt = now.AddDays(7),
                    IsPersistent = false
                },
                new UserSession
                {
                    Id = _nomineeSessionId,
                    UserId = _nominee,
                    CreatedAt = now.AddMinutes(-1),
                    ExpiresAt = now.AddDays(7),
                    IsPersistent = false
                });
            await db.SaveChangesAsync();
            await db.Set<Workspace>().Where(w => w.Id == _default)
                .ExecuteUpdateAsync(setters => setters.SetProperty(w => w.Status, defaultStatus));
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private ValidatedSession OwnerSession() => new(_owner, _ownerSessionId, HashHelper.Sha256("owner"));

    private async Task<(WorkspaceStatus Default, WorkspaceStatus Other)> StatusesAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var admin = Admin(database);
        var statuses = await admin.Set<Workspace>().ToDictionaryAsync(w => w.Id, w => w.Status);
        return (statuses[_default], statuses[_other]);
    }

    /// <summary>Every membership column a lifecycle change must leave alone.</summary>
    private static async Task<string[]> MembershipsAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var admin = Admin(database);
        return await admin.Set<WorkspaceMembership>().OrderBy(m => m.Id)
            .Select(m => m.TenantId + ":" + m.Id + ":" + m.UserId + ":" + m.IsOwner + ":" + m.IsSuspended + ":"
                + m.OwnerApprovedAfterLockId)
            .ToArrayAsync();
    }

    private static async Task<string[]> OffersAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var admin = Admin(database);
        return await admin.Set<WorkspaceOwnerOffer>().OrderBy(o => o.Id)
            .Select(o => o.TenantId + ":" + o.Id + ":" + o.UserId + ":" + o.Kind + ":" + o.ExpectedRevocationId + ":"
                + o.ExpiresAt)
            .ToArrayAsync();
    }

    /// <summary>Holds the decision at its audit insert, after the status update, until released.</summary>
    private sealed class PauseOnAuditInsert : DbCommandInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO audit.\"AuditEvents\"", StringComparison.Ordinal))
            {
                Entered.TrySetResult();
                await Release.Task;
            }

            return result;
        }
    }
}
