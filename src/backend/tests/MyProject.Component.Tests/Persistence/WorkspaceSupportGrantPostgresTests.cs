using System.Data.Common;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Audit;
using MyProject.Application.Tenancy;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Infrastructure.Tenancy.Support;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// Platform support grants, run by the restricted runtime login against the forced row security artifact. A grant
/// confers no membership or workspace authority, exposes aggregates only, and every change commits with its platform
/// audit event or not at all.
/// </summary>
public sealed class WorkspaceSupportGrantPostgresTests
{
    private const string Stamp = "operator-stamp";
    private const string PeerStamp = "peer-stamp";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private FakeTimeProvider _clock = new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
    private readonly Guid _operator = Guid.NewGuid();
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly Guid _otherSessionId = Guid.NewGuid();
    private readonly Guid _peer = Guid.NewGuid();
    private readonly Guid _peerSessionId = Guid.NewGuid();
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _member = Guid.NewGuid();
    private readonly Guid _default = Guid.NewGuid();
    private readonly Guid _second = Guid.NewGuid();
    private readonly Guid _pending = Guid.NewGuid();
    private readonly Guid _roleId = Guid.NewGuid();
    private readonly Guid _memberMembershipId = Guid.NewGuid();

    public enum Change
    {
        Exit,
        Revoke,
        StartAfterExpiry,
        CloseExpired
    }

    public enum Refusal
    {
        Legacy,
        SingleWorkspaceOther,
        PendingWorkspace,
        UnknownWorkspace,
        NotOperator,
        LockedOperator,
        StaleStamp,
        RevokedSession,
        NoVerifiedSignIn,
        OldVerifiedSignIn
    }

    [PostgresFact]
    public async Task Start_EligibleOperator_OpensSessionBoundGrantWithAuditAndNoAccess()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database, reuseScope: true);
        var before = await DatabaseNowAsync(database);

        var result = await Service(db).StartAsync(_default, SupportGrantReason.OwnerRecovery);

        var after = await DatabaseNowAsync(database);
        Assert.Equal(SupportGrantOutcome.Success, result.Outcome);
        var grantId = Assert.NotNull(result.GrantId);
        // The pooled connection kept no scope.
        Assert.Equal(0, await db.Set<Workspace>().CountAsync());

        await using var admin = Admin(database);
        var grant = await admin.Set<WorkspaceSupportGrant>().SingleAsync();
        Assert.Equal((grantId, _operator, _sessionId, _default, SupportGrantReason.OwnerRecovery),
            (grant.Id, grant.OperatorUserId, grant.SessionId, grant.TenantId, grant.Reason));
        Assert.InRange(grant.StartedAt, before, after);
        Assert.Equal((_default, grant.StartedAt.AddMinutes(15)), (result.TenantId, result.ExpiresAt));
        Assert.Equal(grant.StartedAt.AddMinutes(15), grant.ExpiresAt);
        Assert.Null(grant.EndedAt);
        var audit = await admin.AuditEvents.SingleAsync(e => e.Id == grantId);
        Assert.Equal(grant.StartedAt, audit.CreatedAt);
        Assert.Equal((AuditActions.AdminStartWorkspaceSupport, (Guid?)_operator, AuditTargetTypes.User, (Guid?)_operator),
            (audit.Action, audit.UserId, audit.TargetEntityType, audit.TargetEntityId));
        Assert.Equal(Json(new { tenantId = _default, reason = "OwnerRecovery", authorityScope = AuditAuthorityScopes.Platform }),
            Json(audit.Metadata));

        Assert.False(await admin.Set<WorkspaceMembership>().AnyAsync(m => m.UserId == _operator));
        await using var reader = Runtime(database);
        Assert.Null(await reader.ReadWorkspaceAuthorityAsync(_operator, TenantScope.ForTenant(_default)));
    }

    [PostgresTheory]
    [InlineData(Refusal.Legacy, nameof(SupportGrantOutcome.Unavailable))]
    [InlineData(Refusal.SingleWorkspaceOther, nameof(SupportGrantOutcome.Unavailable))]
    [InlineData(Refusal.PendingWorkspace, nameof(SupportGrantOutcome.Missing))]
    [InlineData(Refusal.UnknownWorkspace, nameof(SupportGrantOutcome.Missing))]
    [InlineData(Refusal.NotOperator, nameof(SupportGrantOutcome.Forbidden))]
    [InlineData(Refusal.LockedOperator, nameof(SupportGrantOutcome.Unauthenticated))]
    [InlineData(Refusal.StaleStamp, nameof(SupportGrantOutcome.Unauthenticated))]
    [InlineData(Refusal.RevokedSession, nameof(SupportGrantOutcome.Unauthenticated))]
    [InlineData(Refusal.NoVerifiedSignIn, nameof(SupportGrantOutcome.ReauthenticationRequired))]
    [InlineData(Refusal.OldVerifiedSignIn, nameof(SupportGrantOutcome.ReauthenticationRequired))]
    public async Task Start_Refused_WritesNothing(Refusal refusal, string expected)
    {
        await using var database = await SeedAsync(installation: refusal switch
        {
            Refusal.Legacy => null,
            Refusal.SingleWorkspaceOther => false,
            _ => true
        });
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
            _ => "SELECT 1"
        });
        var target = refusal switch
        {
            Refusal.SingleWorkspaceOther => _second,
            Refusal.PendingWorkspace => _pending,
            Refusal.UnknownWorkspace => Guid.NewGuid(),
            _ => _default
        };
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database);

        var result = await Service(db).StartAsync(target, SupportGrantReason.SupportRequest);

        Assert.Equal(new SupportGrantResult(Enum.Parse<SupportGrantOutcome>(expected)), result);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Start_UndefinedReason_Throws()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            Service(db).StartAsync(_default, (SupportGrantReason)42));
    }

    [PostgresFact]
    public async Task Start_OpenGrantFromAnySession_IsConflict_UntilItExpires()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var first = await Service(db).StartAsync(_default, SupportGrantReason.SupportRequest);
        var before = await SnapshotAsync(database);

        Assert.Equal(SupportGrantOutcome.Conflict,
            (await Service(db, session: _otherSessionId).StartAsync(_second, SupportGrantReason.SupportRequest)).Outcome);
        Assert.Equal(before, await SnapshotAsync(database));

        // No extension: the deadline is exclusive, and the next start closes the expired grant with its own event.
        await AgeGrantsAsync(database, TimeSpan.FromMinutes(15));
        var second = await Service(db, session: _otherSessionId).StartAsync(_second, SupportGrantReason.LifecycleReview);

        Assert.Equal(SupportGrantOutcome.Success, second.Outcome);
        await using var admin = Admin(database);
        var expired = await admin.Set<WorkspaceSupportGrant>().SingleAsync(g => g.Id == first.GrantId);
        var started = await admin.Set<WorkspaceSupportGrant>().SingleAsync(g => g.Id == second.GrantId);
        // One database instant decides the expiry, ends the old grant and starts the new one.
        Assert.Equal((SupportGrantEndReason.Expired, (Guid?)null, started.StartedAt),
            (expired.EndReason, expired.EndedByUserId, expired.EndedAt!.Value));
        Assert.True(expired.EndedAt >= expired.ExpiresAt);
        var expiry = await admin.AuditEvents.SingleAsync(e => e.Action == AuditActions.ExpireWorkspaceSupport);
        Assert.Null(expiry.UserId);
        Assert.Equal(Json(new { tenantId = _default, grantId = first.GrantId, authorityScope = AuditAuthorityScopes.Platform }),
            Json(expiry.Metadata));
        Assert.Equal(1, await admin.Set<WorkspaceSupportGrant>().CountAsync(g => g.EndedAt == null));
    }

    [PostgresFact]
    public async Task Start_SecondOpenGrantInserted_IsRefusedByPartialUniqueIndex()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var first = await Service(db).StartAsync(_default, SupportGrantReason.SupportRequest);
        Assert.Equal(SupportGrantOutcome.Success, first.Outcome);

        var auditId = Guid.NewGuid();
        var at = _clock.GetUtcNow().UtcDateTime;
        var exception = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(database, $"""
            INSERT INTO audit."AuditEvents" ("Id", "Action", "UserId", "CreatedAt")
            VALUES ('{auditId}', 'AdminStartWorkspaceSupport', '{_operator}', '{at:O}');
            INSERT INTO auth."WorkspaceSupportGrants"
                ("Id", "OperatorUserId", "SessionId", "TenantId", "Reason", "StartedAt", "ExpiresAt")
            VALUES ('{auditId}', '{_operator}', '{_otherSessionId}', '{_second}', 'SupportRequest', '{at:O}',
                '{at.AddMinutes(15):O}');
            """));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, exception.SqlState);
        Assert.Equal(WorkspaceSupportGrantConfiguration.OpenPerOperatorIndex, exception.ConstraintName);

        // The lifetime is fixed in the schema too.
        var longer = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(database, $"""
            UPDATE auth."WorkspaceSupportGrants" SET "ExpiresAt" = "ExpiresAt" + interval '1 minute'
            WHERE "Id" = '{first.GrantId}'
            """));
        Assert.Equal(PostgresErrorCodes.CheckViolation, longer.SqlState);
    }

    [PostgresFact]
    public async Task Start_AuditInsertFails_RollsBackTheGrant()
    {
        await using var database = await SeedAsync();
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database, interceptor: new FailAuditInsert());

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() =>
            Service(db).StartAsync(_default, SupportGrantReason.SupportRequest));
        Assert.IsType<PostgresException>(exception.InnerException);

        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresTheory]
    [InlineData(Change.Exit)]
    [InlineData(Change.Revoke)]
    [InlineData(Change.StartAfterExpiry)]
    [InlineData(Change.CloseExpired)]
    public async Task Change_AuditInsertFails_RollsBackTheGrantChange(Change change)
    {
        await using var database = await SeedAsync();
        await using (var setup = Runtime(database))
        {
            Assert.Equal(SupportGrantOutcome.Success,
                (await Service(setup).StartAsync(_default, SupportGrantReason.SupportRequest)).Outcome);
        }
        if (change is Change.StartAfterExpiry or Change.CloseExpired)
        {
            await AgeGrantsAsync(database, TimeSpan.FromMinutes(15));
        }
        await using var admin = Admin(database);
        var grantId = (await admin.Set<WorkspaceSupportGrant>().SingleAsync()).Id;
        var before = await SnapshotAsync(database);
        await using var db = Runtime(database, interceptor: new FailAuditInsert());

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => change switch
        {
            Change.Exit => Service(db).ExitAsync(grantId),
            Change.Revoke => PeerService(db).RevokeAsync(grantId),
            Change.StartAfterExpiry => Service(db).StartAsync(_second, SupportGrantReason.SupportRequest),
            _ => Service(db).CloseExpiredAsync()
        });

        Assert.IsType<PostgresException>(exception.InnerException);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Start_TransientFailure_RetriesWithTheSameIdentity()
    {
        await using var database = await SeedAsync();
        var interceptor = new FailFirstAuditInsert();
        await using var db = Runtime(database, interceptor: interceptor);

        var result = await Service(db).StartAsync(_default, SupportGrantReason.SupportRequest);

        Assert.Equal((SupportGrantOutcome.Success, 2), (result.Outcome, interceptor.Inserts));
        await using var admin = Admin(database);
        Assert.Equal(result.GrantId, (await admin.Set<WorkspaceSupportGrant>().SingleAsync()).Id);
        Assert.Equal(result.GrantId, (await admin.AuditEvents.SingleAsync()).Id);
    }

    [PostgresFact]
    public async Task Start_CommitOutcomeUnknown_IsNeverRepeated()
    {
        await using var database = await SeedAsync();
        var before = await SnapshotAsync(database);
        var commit = new FailCommit();
        await using var db = Runtime(database, interceptor: commit);

        await Assert.ThrowsAsync<WorkspaceWriteOutcomeUnknownException>(() =>
            Service(db).StartAsync(_default, SupportGrantReason.SupportRequest));

        Assert.Equal(1, commit.Commits);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Start_SessionRevokedWhileWaiting_IsUnauthenticatedAfterTheLock()
    {
        await using var database = await SeedAsync();
        var before = await SnapshotAsync(database);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""
            UPDATE auth."Sessions" SET "RevokedAt" = '{_clock.GetUtcNow().UtcDateTime:O}' WHERE "Id" = '{_sessionId}'
            """);
        await using var db = Runtime(database);

        var start = Service(db).StartAsync(_default, SupportGrantReason.SupportRequest);
        Assert.Contains("\"Sessions\"", await WaitUntilRuntimeBlocksAsync(database), StringComparison.Ordinal);
        await blocker.CommitAsync();

        Assert.Equal(SupportGrantOutcome.Unauthenticated, (await start.WaitAsync(Timeout)).Outcome);
        Assert.Equal(before, await SnapshotAsync(database));
    }

    [PostgresFact]
    public async Task Start_WorkspaceSuspendedWhileWaiting_GrantsDiagnosticsOfTheSuspendedWorkspace()
    {
        await using var database = await SeedAsync();
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""
            UPDATE auth."Workspaces" SET "Status" = 'Suspended' WHERE "Id" = '{_default}'
            """);
        await using var db = Runtime(database);

        var start = Service(db).StartAsync(_default, SupportGrantReason.LifecycleReview);
        await WaitUntilRuntimeBlocksAsync(database);
        await blocker.CommitAsync();

        var result = await start.WaitAsync(Timeout);
        Assert.Equal(SupportGrantOutcome.Success, result.Outcome);
        var (outcome, diagnostics) = await Service(db).ReadDiagnosticsAsync(result.GrantId!.Value);
        Assert.Equal((SupportGrantOutcome.Success, "Suspended"), (outcome, diagnostics?.Status));
    }

    [PostgresFact]
    public async Task Diagnostics_HolderSession_ReturnsAggregatesOnly()
    {
        await using var database = await SeedAsync();
        await ExecuteAsync(database, $"""
            UPDATE auth."WorkspaceMemberships" SET "Suspended" = true WHERE "Id" = '{_memberMembershipId}'
            """);
        await using var db = Runtime(database);
        var grant = await Service(db).StartAsync(_default, SupportGrantReason.SupportRequest);

        var (outcome, diagnostics) = await Service(db).ReadDiagnosticsAsync(grant.GrantId!.Value);

        Assert.Equal(SupportGrantOutcome.Success, outcome);
        Assert.Equal(new WorkspaceSupportDiagnostics(grant.GrantId.Value, _default, "Default", "Active",
            grant.ExpiresAt!.Value, MemberCount: 2, SuspendedMemberCount: 1, OwnerCount: 1, SuspendedOwnerCount: 0,
            RecoverableOwnerCount: 1), diagnostics);
    }

    [PostgresFact]
    public async Task Diagnostics_FrozenWorkspace_ReportsNoRecoverableOwner()
    {
        await using var database = await SeedAsync();
        await RevokeOwnershipAsync(database, _owner);
        await using var db = Runtime(database);
        var grant = await Service(db).StartAsync(_default, SupportGrantReason.OwnerRecovery);

        var (outcome, diagnostics) = await Service(db).ReadDiagnosticsAsync(grant.GrantId!.Value);

        Assert.Equal(SupportGrantOutcome.Success, outcome);
        Assert.Equal((1, 0), (diagnostics!.OwnerCount, diagnostics.RecoverableOwnerCount));
    }

    [PostgresFact]
    public async Task Diagnostics_RecheckedOnEveryRead()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var grantId = (await Service(db).StartAsync(_default, SupportGrantReason.SupportRequest)).GrantId!.Value;
        Assert.Equal(SupportGrantOutcome.Success, (await Service(db).ReadDiagnosticsAsync(grantId)).Outcome);

        // Another session of the same operator, and a peer, never read it.
        Assert.Equal(SupportGrantOutcome.Missing,
            (await Service(db, session: _otherSessionId).ReadDiagnosticsAsync(grantId)).Outcome);
        Assert.Equal(SupportGrantOutcome.Missing, (await PeerService(db).ReadDiagnosticsAsync(grantId)).Outcome);

        await ExecuteAsync(database, """UPDATE auth."WorkspaceInstallation" SET "Multiple" = false""");
        await ExecuteAsync(database, $"""UPDATE auth."WorkspaceInstallation" SET "DefaultWorkspaceId" = '{_second}'""");
        Assert.Equal(SupportGrantOutcome.Unavailable, (await Service(db).ReadDiagnosticsAsync(grantId)).Outcome);
        await ExecuteAsync(database, $"""UPDATE auth."WorkspaceInstallation" SET "DefaultWorkspaceId" = '{_default}'""");
        Assert.Equal(SupportGrantOutcome.Success, (await Service(db).ReadDiagnosticsAsync(grantId)).Outcome);

        await using var admin = Admin(database);
        var role = await admin.UserRoles.SingleAsync(r => r.UserId == _operator);
        admin.UserRoles.Remove(role);
        await admin.SaveChangesAsync();
        Assert.Equal(SupportGrantOutcome.Forbidden, (await Service(db).ReadDiagnosticsAsync(grantId)).Outcome);
        admin.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _operator, RoleId = role.RoleId });
        await admin.SaveChangesAsync();

        await AgeGrantsAsync(database, TimeSpan.FromMinutes(15));
        Assert.Equal(SupportGrantOutcome.Missing, (await Service(db).ReadDiagnosticsAsync(grantId)).Outcome);

        await ExecuteAsync(database, $"""
            UPDATE auth."Sessions" SET "RevokedAt" = '{_clock.GetUtcNow().UtcDateTime:O}' WHERE "Id" = '{_sessionId}'
            """);
        Assert.Equal(SupportGrantOutcome.Unauthenticated, (await Service(db).ReadDiagnosticsAsync(grantId)).Outcome);
    }

    [PostgresFact]
    public async Task Runtime_CannotExtendOrReopenAGrant()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var grantId = (await Service(db).StartAsync(_default, SupportGrantReason.SupportRequest)).GrantId!.Value;
        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE auth."WorkspaceSupportGrants"
            SET "StartedAt" = "StartedAt" + interval '1 hour', "ExpiresAt" = "ExpiresAt" + interval '1 hour'
            WHERE "Id" = {grantId}
            """));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        Assert.Equal(SupportGrantOutcome.Success, (await Service(db).ExitAsync(grantId)).Outcome);
        Assert.Equal(0, await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE auth."WorkspaceSupportGrants" SET "EndedAt" = NULL, "EndReason" = NULL, "EndedByUserId" = NULL
            WHERE "Id" = {grantId}
            """));
        Assert.Equal(SupportGrantOutcome.Missing, (await Service(db).ReadDiagnosticsAsync(grantId)).Outcome);
    }

    [PostgresTheory]
    [InlineData(10)]
    [InlineData(-16)]
    public async Task Grant_SkewedApplicationClock_FollowsTheDatabaseClockOnly(int skewMinutes)
    {
        // An application host whose clock runs ahead could otherwise post-date the start and extend the deadline, and
        // one that runs behind could keep an expired grant open.
        _clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(
            DateTimeOffset.UtcNow.AddMinutes(skewMinutes).ToUnixTimeSeconds()));
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var before = await DatabaseNowAsync(database);
        var start = await Service(db).StartAsync(_default, SupportGrantReason.SupportRequest);
        var after = await DatabaseNowAsync(database);
        var grantId = start.GrantId!.Value;

        Assert.InRange(start.ExpiresAt!.Value, before.AddMinutes(15), after.AddMinutes(15));
        Assert.Equal(SupportGrantOutcome.Success, (await Service(db).ReadDiagnosticsAsync(grantId)).Outcome);
        Assert.True(Assert.Single((await Service(db).ListOpenAsync()).Grants!).CanInspect);

        await AgeGrantsAsync(database, TimeSpan.FromMinutes(15));
        await using var runtime = database.CreateRuntimeDataSource();
        Assert.All((await CountAsync(runtime, readOnly: true,
            $"SELECT set_config('app.support_grant', '{grantId}', true)")).Values, count => Assert.Equal(0, count));
        Assert.Equal(SupportGrantOutcome.Missing, (await Service(db).ReadDiagnosticsAsync(grantId)).Outcome);
        Assert.Empty((await Service(db).ListOpenAsync()).Grants!);
        Assert.Equal(SupportGrantOutcome.Success, (await Service(db).ExitAsync(grantId)).Outcome);

        await using var admin = Admin(database);
        var ended = await admin.Set<WorkspaceSupportGrant>().SingleAsync();
        Assert.Equal((SupportGrantEndReason.Expired, (Guid?)null), (ended.EndReason, ended.EndedByUserId));
        Assert.True(ended.EndedAt >= ended.ExpiresAt);
    }

    [PostgresFact]
    public async Task Runtime_DirectStart_AcceptsOnlyDatabaseTimeOfTheWritingTransaction()
    {
        await using var database = await SeedAsync();
        await using var runtime = database.CreateRuntimeDataSource();

        // The same row is accepted at the database clock, so the refusals below are the policy's alone.
        Assert.Null(await TryRuntimeAsync(runtime, StartSql("pg_catalog.statement_timestamp()"), commit: false));
        foreach (var startedAt in new[]
                 {
                     "pg_catalog.statement_timestamp() + interval '1 millisecond'",
                     "pg_catalog.statement_timestamp() + interval '10 minutes'",
                     "pg_catalog.transaction_timestamp() - interval '1 millisecond'"
                 })
        {
            var error = await TryRuntimeAsync(runtime, StartSql(startedAt), commit: false);
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error?.SqlState);
            Assert.Contains("row-level security", error!.MessageText, StringComparison.Ordinal);
        }

        await using var admin = Admin(database);
        Assert.False(await admin.Set<WorkspaceSupportGrant>().AnyAsync());

        string StartSql(string startedAt)
        {
            var id = Guid.NewGuid();
            return $"""
                INSERT INTO audit."AuditEvents" ("Id", "Action", "UserId", "CreatedAt")
                VALUES ('{id}', 'AdminStartWorkspaceSupport', '{_operator}', pg_catalog.statement_timestamp());
                INSERT INTO auth."WorkspaceSupportGrants"
                    ("Id", "OperatorUserId", "SessionId", "TenantId", "Reason", "StartedAt", "ExpiresAt")
                SELECT '{id}', '{_operator}', '{_sessionId}', '{_default}', 'SupportRequest', t, t + interval '15 minutes'
                FROM (SELECT {startedAt} AS t) s;
                """;
        }
    }

    [PostgresFact]
    public async Task Runtime_DirectEnd_TiesTheReasonToTheCloserTheDeadlineAndTheDatabaseClock()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var grantId = (await Service(db).StartAsync(_default, SupportGrantReason.SupportRequest)).GrantId!.Value;
        await using var runtime = database.CreateRuntimeDataSource();
        string End(string reason, string? closer, string endedAt = "pg_catalog.statement_timestamp()") => $"""
            UPDATE auth."WorkspaceSupportGrants"
            SET "EndedAt" = {endedAt}, "EndReason" = '{reason}', "EndedByUserId" = {(closer is null ? "NULL" : $"'{closer}'")}
            WHERE "Id" = '{grantId}'
            """;

        // Before the deadline: no expiry, no anonymous or self-unnamed exit, and no instant off the database clock.
        var early = await TryRuntimeAsync(runtime, End("Expired", null), false);
        Assert.Equal((PostgresErrorCodes.CheckViolation, WorkspaceSupportGrantConfiguration.EndCheck),
            (early?.SqlState, early?.ConstraintName));
        Assert.Equal(PostgresErrorCodes.CheckViolation, (await TryRuntimeAsync(runtime, End("Exited", null), false))?.SqlState);
        Assert.Equal(PostgresErrorCodes.CheckViolation, (await TryRuntimeAsync(runtime, End("Revoked", null), false))?.SqlState);
        Assert.Equal(PostgresErrorCodes.CheckViolation,
            (await TryRuntimeAsync(runtime, End("Expired", _peer.ToString()), false))?.SqlState);
        // Post-dating an end past the deadline would let the runtime record an expiry that has not happened.
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await TryRuntimeAsync(runtime,
            End("Expired", null, "pg_catalog.statement_timestamp() + interval '16 minutes'"), false))?.SqlState);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await TryRuntimeAsync(runtime,
            End("Exited", _operator.ToString(), "pg_catalog.transaction_timestamp() - interval '1 millisecond'"), false))?.SqlState);
        Assert.Null(await TryRuntimeAsync(runtime, End("Exited", _operator.ToString()), false));

        // After the deadline: only an expiry with no closer.
        await AgeGrantsAsync(database, TimeSpan.FromMinutes(15));
        Assert.Equal(PostgresErrorCodes.CheckViolation,
            (await TryRuntimeAsync(runtime, End("Exited", _operator.ToString()), false))?.SqlState);
        Assert.Equal(PostgresErrorCodes.CheckViolation,
            (await TryRuntimeAsync(runtime, End("Revoked", _peer.ToString()), false))?.SqlState);
        Assert.Equal(PostgresErrorCodes.CheckViolation,
            (await TryRuntimeAsync(runtime, End("Expired", _operator.ToString()), false))?.SqlState);
        Assert.Null(await TryRuntimeAsync(runtime, End("Expired", null), true));

        await using var admin = Admin(database);
        var ended = await admin.Set<WorkspaceSupportGrant>().SingleAsync();
        Assert.Equal((SupportGrantEndReason.Expired, (Guid?)null), (ended.EndReason, ended.EndedByUserId));
    }

    [PostgresFact]
    public async Task SupportScope_RawRuntime_ExposesOnlyTheGrantWorkspaceAndMemberships()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var grantId = (await Service(db).StartAsync(_default, SupportGrantReason.SupportRequest)).GrantId!.Value;
        await using var runtime = database.CreateRuntimeDataSource();

        await using var seeded = Admin(database);
        seeded.AddRange(
            new AssistantWorkspaceKey { TenantId = _default, Provider = "Example", Revision = Guid.NewGuid(), EncryptedKey = "sealed" },
            new AssistantFundingUsage
            {
                TenantId = _default,
                Provider = "Example",
                Source = "Workspace",
                Model = "sample",
                Day = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime),
                Requests = 1
            });
        await seeded.SaveChangesAsync();
        var visible = await CountAsync(runtime, readOnly: true, $"SELECT set_config('app.support_grant', '{grantId}', true)");
        Assert.Equal(new Dictionary<string, long>
        {
            ["Workspaces"] = 1,
            ["WorkspaceMemberships"] = 2,
            ["WorkspaceRoles"] = 0,
            ["WorkspaceRoleAssignments"] = 0,
            ["WorkspaceRolePermissions"] = 0,
            ["WorkspaceOwnerOffers"] = 0,
            ["WorkspaceInvitations"] = 0,
            ["WorkspaceAuditEvents"] = 0,
            ["AssistantWorkspaceUsage"] = 0,
            ["AssistantWorkspacePolicies"] = 0,
            ["AssistantFundingUsage"] = 0,
            ["AssistantWorkspaceKeys"] = 0,
            ["WorkspaceConversations"] = 0,
            ["WorkspaceExchanges"] = 0
        }, visible);
        Assert.Equal([_default], await VisibleWorkspacesAsync(runtime,
            $"SELECT set_config('app.support_grant', '{grantId}', true)"));

        // A writable transaction, a competing scope, an unknown grant and an ended grant see nothing.
        Assert.All((await CountAsync(runtime, readOnly: false,
            $"SELECT set_config('app.support_grant', '{grantId}', true)")).Values, count => Assert.Equal(0, count));
        // A competing workspace scope fails closed for both policies.
        var tenant = await CountAsync(runtime, readOnly: true,
            $"SELECT set_config('app.support_grant', '{grantId}', true), set_config('app.tenant_id', '{_second}', true)");
        Assert.Equal((0, 0), (tenant["Workspaces"], tenant["WorkspaceMemberships"]));
        Assert.Empty(await VisibleWorkspacesAsync(runtime,
            $"SELECT set_config('app.support_grant', '{grantId}', true), set_config('app.tenant_id', '{_second}', true)"));
        foreach (var competing in new[] { "app.owner_offer', 'nominate", "app.invitation_owner', '" + Guid.NewGuid(),
                     "app.history_membership_id', '" + Guid.NewGuid(), "app.invitation', '" + Guid.NewGuid(), "app.platform_directory', '" + _operator })
        {
            Assert.All((await CountAsync(runtime, readOnly: true,
                $"SELECT set_config('app.support_grant', '{grantId}', true), set_config('{competing}', true)"))
                .Where(c => c.Key is "Workspaces" or "WorkspaceMemberships" or "WorkspaceRoles"), c => Assert.Equal(0, c.Value));
        }
        Assert.All((await CountAsync(runtime, readOnly: true,
            $"SELECT set_config('app.support_grant', '{Guid.NewGuid()}', true)")).Values, count => Assert.Equal(0, count));
        Assert.Equal(SupportGrantOutcome.Success, (await Service(db).ExitAsync(grantId)).Outcome);
        Assert.All((await CountAsync(runtime, readOnly: true,
            $"SELECT set_config('app.support_grant', '{grantId}', true)")).Values, count => Assert.Equal(0, count));
    }

    [PostgresFact]
    public async Task Bind_SupportScope_ExcludesEveryOtherScope()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var strategy = db.Database.CreateExecutionStrategy();

        // Writable transactions never bind support diagnostics.
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DirectoryTransaction.BindSupportReadAsync(db, Guid.NewGuid(), CancellationToken.None));
        });

        // Neither scope can follow the other in one transaction.
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
            await DirectoryTransaction.BindSupportReadAsync(db, Guid.NewGuid(), CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DirectoryTransaction.BindWorkspaceAsync(db, _default, CancellationToken.None));
        });
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
            await DirectoryTransaction.BindPlatformReadAsync(db, _operator, CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DirectoryTransaction.BindSupportReadAsync(db, Guid.NewGuid(), CancellationToken.None));
        });
    }

    [PostgresTheory]
    [InlineData("Exited", true, "\"ExpiresAt\"", false)]
    [InlineData("Revoked", true, "\"ExpiresAt\"", false)]
    [InlineData("Expired", false, "\"ExpiresAt\" - interval '1 microsecond'", false)]
    [InlineData("Exited", true, "\"ExpiresAt\" - interval '1 microsecond'", true)]
    [InlineData("Expired", false, "\"ExpiresAt\"", true)]
    public async Task EndCheck_DeadlineIsExclusiveForExitAndInclusiveForExpiry(string reason, bool closer, string endedAt,
        bool accepted)
    {
        // The owner bypasses the clock window, so only the check decides the exact boundary.
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var grantId = (await Service(db).StartAsync(_default, SupportGrantReason.SupportRequest)).GrantId!.Value;
        var update = ExecuteAsync(database, $"""
            UPDATE auth."WorkspaceSupportGrants"
            SET "EndedAt" = {endedAt}, "EndReason" = '{reason}', "EndedByUserId" = {(closer ? $"'{_peer}'" : "NULL")}
            WHERE "Id" = '{grantId}'
            """);

        if (accepted)
        {
            await update;
            return;
        }

        var error = await Assert.ThrowsAsync<PostgresException>(() => update);
        Assert.Equal((PostgresErrorCodes.CheckViolation, WorkspaceSupportGrantConfiguration.EndCheck),
            (error.SqlState, error.ConstraintName));
    }

    [PostgresFact]
    public async Task Exit_FromAnyCurrentSessionOfTheHolder_EndsWithAudit()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var start = await Service(db).StartAsync(_default, SupportGrantReason.SupportRequest);
        var grantId = start.GrantId!.Value;
        var before = await SnapshotAsync(database);

        Assert.Equal(SupportGrantOutcome.Missing, (await PeerService(db).ExitAsync(grantId)).Outcome);
        Assert.Equal(SupportGrantOutcome.Missing, (await Service(db).ExitAsync(Guid.NewGuid())).Outcome);
        Assert.Equal(before, await SnapshotAsync(database));

        // No recent sign-in is needed to give access up.
        await ExecuteAsync(database, """UPDATE auth."Sessions" SET "VerifiedSignInAt" = NULL""");
        var result = await Service(db, session: _otherSessionId).ExitAsync(grantId);

        Assert.Equal(new SupportGrantResult(SupportGrantOutcome.Success, grantId, _default, start.ExpiresAt), result);
        await using var admin = Admin(database);
        var grant = await admin.Set<WorkspaceSupportGrant>().SingleAsync();
        Assert.Equal((SupportGrantEndReason.Exited, (Guid?)_operator), (grant.EndReason, grant.EndedByUserId));
        Assert.InRange(grant.EndedAt!.Value, grant.StartedAt, grant.ExpiresAt.AddTicks(-1));
        var audit = await admin.AuditEvents.SingleAsync(e => e.Action == AuditActions.AdminExitWorkspaceSupport);
        Assert.Equal(((Guid?)_operator, (Guid?)_operator), (audit.UserId, audit.TargetEntityId));
        Assert.Equal(SupportGrantOutcome.Missing, (await Service(db).ExitAsync(grantId)).Outcome);
        Assert.Equal(SupportGrantOutcome.Missing, (await Service(db).ReadDiagnosticsAsync(grantId)).Outcome);
    }

    [PostgresFact]
    public async Task Revoke_PeerWithRecentProof_EndsWithAudit()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var grantId = (await Service(db).StartAsync(_default, SupportGrantReason.SecurityIncident)).GrantId!.Value;

        Assert.Equal(SupportGrantOutcome.Conflict, (await Service(db).RevokeAsync(grantId)).Outcome);
        await ExecuteAsync(database, $"""
            UPDATE auth."Sessions" SET "VerifiedSignInAt" = NULL WHERE "Id" = '{_peerSessionId}'
            """);
        Assert.Equal(SupportGrantOutcome.ReauthenticationRequired, (await PeerService(db).RevokeAsync(grantId)).Outcome);
        await RefreshProofAsync(database, _peerSessionId);

        var result = await PeerService(db).RevokeAsync(grantId);

        Assert.Equal(SupportGrantOutcome.Success, result.Outcome);
        await using var admin = Admin(database);
        var grant = await admin.Set<WorkspaceSupportGrant>().SingleAsync();
        Assert.Equal((SupportGrantEndReason.Revoked, (Guid?)_peer), (grant.EndReason, grant.EndedByUserId));
        var audit = await admin.AuditEvents.SingleAsync(e => e.Action == AuditActions.AdminRevokeWorkspaceSupport);
        Assert.Equal(((Guid?)_peer, (Guid?)_operator), (audit.UserId, audit.TargetEntityId));
        Assert.Equal(SupportGrantOutcome.Missing, (await PeerService(db).RevokeAsync(grantId)).Outcome);
    }

    [PostgresFact]
    public async Task Revoke_ExpiredGrant_IsRecordedAsExpired()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var grantId = (await Service(db).StartAsync(_default, SupportGrantReason.SupportRequest)).GrantId!.Value;
        await AgeGrantsAsync(database, TimeSpan.FromMinutes(20));

        Assert.Equal(SupportGrantOutcome.Success, (await PeerService(db).RevokeAsync(grantId)).Outcome);

        await using var admin = Admin(database);
        var expired = await admin.Set<WorkspaceSupportGrant>().SingleAsync();
        Assert.Equal(SupportGrantEndReason.Expired, expired.EndReason);
        Assert.Null(expired.EndedByUserId);
        Assert.True(expired.EndedAt >= expired.ExpiresAt);
        Assert.Null((await admin.AuditEvents.SingleAsync(e => e.Action == AuditActions.ExpireWorkspaceSupport)).UserId);
    }

    [PostgresFact]
    public async Task ListOpen_OperatorsOnly_ShowsUnexpiredOpenGrants()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var grant = await Service(db).StartAsync(_default, SupportGrantReason.SupportRequest);

        var (outcome, grants) = await PeerService(db).ListOpenAsync();

        Assert.Equal(SupportGrantOutcome.Success, outcome);
        var expiresAt = grant.ExpiresAt!.Value;
        Assert.Equal(new SupportGrantEntry(grant.GrantId!.Value, _operator, _default, SupportGrantReason.SupportRequest,
            expiresAt.AddMinutes(-15), expiresAt, CanInspect: false), Assert.Single(grants!));

        // Only the holder's starting session can inspect, exactly as diagnostics decide.
        Assert.True(Assert.Single((await Service(db).ListOpenAsync()).Grants!).CanInspect);
        Assert.False(Assert.Single((await Service(db, session: _otherSessionId).ListOpenAsync()).Grants!).CanInspect);
        Assert.Equal(SupportGrantOutcome.Missing,
            (await Service(db, session: _otherSessionId).ReadDiagnosticsAsync(grant.GrantId.Value)).Outcome);
        await ExecuteAsync(database, $"""
            UPDATE auth."WorkspaceInstallation" SET "Multiple" = false, "DefaultWorkspaceId" = '{_second}'
            """);
        Assert.False(Assert.Single((await Service(db).ListOpenAsync()).Grants!).CanInspect);
        Assert.Equal(SupportGrantOutcome.Unavailable, (await Service(db).ReadDiagnosticsAsync(grant.GrantId.Value)).Outcome);
        await ExecuteAsync(database, $"""UPDATE auth."WorkspaceInstallation" SET "DefaultWorkspaceId" = '{_default}'""");
        Assert.True(Assert.Single((await Service(db).ListOpenAsync()).Grants!).CanInspect);

        await AgeGrantsAsync(database, TimeSpan.FromMinutes(15));
        Assert.Empty((await PeerService(db).ListOpenAsync()).Grants!);

        await ExecuteAsync(database, $"""DELETE FROM auth."UserRoles" WHERE "UserId" = '{_peer}'""");
        Assert.Equal((SupportGrantOutcome.Forbidden, (IReadOnlyList<SupportGrantEntry>?)null),
            await PeerService(db).ListOpenAsync());
    }

    [PostgresFact]
    public async Task CloseExpired_System_ClosesOnlyExpiredGrantsWithAudit()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var first = await Service(db).StartAsync(_default, SupportGrantReason.SupportRequest);
        await AgeGrantsAsync(database, TimeSpan.FromMinutes(10));
        var second = await PeerService(db).StartAsync(_default, SupportGrantReason.SupportRequest);
        await AgeGrantsAsync(database, TimeSpan.FromMinutes(5));

        Assert.Equal(1, await Service(db).CloseExpiredAsync());
        Assert.Equal(0, await Service(db).CloseExpiredAsync());

        await using var admin = Admin(database);
        var closed = await admin.Set<WorkspaceSupportGrant>().SingleAsync(g => g.Id == first.GrantId);
        Assert.Equal((SupportGrantEndReason.Expired, (Guid?)null), (closed.EndReason, closed.EndedByUserId));
        Assert.True(closed.EndedAt >= closed.ExpiresAt);
        Assert.Null((await admin.Set<WorkspaceSupportGrant>().SingleAsync(g => g.Id == second.GrantId)).EndedAt);
        var audit = await admin.AuditEvents.SingleAsync(e => e.Action == AuditActions.ExpireWorkspaceSupport);
        Assert.Equal(((Guid?)null, (Guid?)_operator), (audit.UserId, audit.TargetEntityId));
    }

    [PostgresFact]
    public async Task Installer_RunTwice_KeepsVerifiedPolicies()
    {
        await using var database = await SeedAsync();
        await WorkspaceDirectorySchema.ApplyRowSecurityAsync(database, database.OwnerRole);
        await VerifyDirectoryAsync(database);
    }

    [PostgresFact]
    public async Task Installer_UpgradeFromDirectoryWithoutSupportPolicies_InstallsAndVerifies()
    {
        await using var database = await SeedAsync();
        await ExecuteAsync(database, """
            DROP POLICY support_diagnostics ON auth."Workspaces";
            DROP POLICY support_diagnostics ON auth."WorkspaceMemberships";
            """);
        await WorkspaceDirectorySchema.ApplyRowSecurityAsync(database, database.OwnerRole);
        await VerifyDirectoryAsync(database);
    }

    [PostgresTheory]
    [InlineData("""DROP INDEX auth."IX_WorkspaceSupportGrants_OpenOperator" """)]
    [InlineData("""ALTER TABLE auth."WorkspaceSupportGrants" DROP CONSTRAINT "CK_WorkspaceSupportGrant_Lifetime" """)]
    [InlineData("""ALTER TABLE auth."WorkspaceSupportGrants" DROP CONSTRAINT "FK_WorkspaceSupportGrants_AuditEvents_Id" """)]
    [InlineData("""ALTER TABLE auth."WorkspaceSupportGrants" DROP CONSTRAINT "FK_WorkspaceSupportGrants_Workspaces_TenantId" """)]
    [InlineData("""ALTER TABLE auth."WorkspaceSupportGrants" DROP CONSTRAINT "CK_WorkspaceSupportGrant_End" """)]
    [InlineData("""
        ALTER TABLE auth."WorkspaceSupportGrants" DROP CONSTRAINT "CK_WorkspaceSupportGrant_End";
        ALTER TABLE auth."WorkspaceSupportGrants" ADD CONSTRAINT "CK_WorkspaceSupportGrant_End" CHECK (
            ("EndedAt" IS NULL AND "EndReason" IS NULL AND "EndedByUserId" IS NULL)
            OR ("EndedAt" IS NOT NULL AND "EndedAt" >= "StartedAt"
                AND "EndReason" IN ('Exited', 'Revoked', 'Expired')
                AND ("EndReason" = 'Expired' OR "EndedByUserId" IS NOT NULL)))
        """)]
    public async Task Verifier_SupportGrantSafeguardMissing_Fails(string drift)
    {
        await using var database = await SeedAsync();
        await ExecuteAsync(database, drift);
        var exception = await Assert.ThrowsAsync<PostgresException>(() => VerifyDirectoryAsync(database));
        Assert.Contains("support grant safeguards", exception.MessageText, StringComparison.Ordinal);
    }

    [PostgresTheory]
    [InlineData("support_start", """
        CREATE POLICY support_start ON auth."WorkspaceSupportGrants" FOR INSERT WITH CHECK ("EndedAt" IS NULL)
        """)]
    [InlineData("support_end", """
        CREATE POLICY support_end ON auth."WorkspaceSupportGrants" FOR UPDATE
            USING ("EndedAt" IS NULL) WITH CHECK ("EndedAt" IS NOT NULL AND "EndReason" IS NOT NULL)
        """)]
    public async Task Verifier_SupportGrantPolicyWithoutDatabaseClock_Fails(string policy, string create)
    {
        await using var database = await SeedAsync();
        await ExecuteAsync(database, $"""
            DROP POLICY {policy} ON auth."WorkspaceSupportGrants";
            {create};
            COMMENT ON POLICY {policy} ON auth."WorkspaceSupportGrants" IS 'workspace-directory-row-security v1';
            """);
        var exception = await Assert.ThrowsAsync<PostgresException>(() => VerifyDirectoryAsync(database));
        Assert.Contains($"WorkspaceSupportGrants.{policy}", exception.MessageText, StringComparison.Ordinal);

        // The installer replaces the older version of its own policy.
        await WorkspaceDirectorySchema.ApplyRowSecurityAsync(database, database.OwnerRole);
        await VerifyDirectoryAsync(database);
    }

    [PostgresFact]
    public async Task Verifier_SupportPolicyMissing_Fails()
    {
        await using var database = await SeedAsync();
        await ExecuteAsync(database, """DROP POLICY support_diagnostics ON auth."WorkspaceMemberships" """);
        var exception = await Assert.ThrowsAsync<PostgresException>(() => VerifyDirectoryAsync(database));
        Assert.Contains("WorkspaceMemberships.support_diagnostics", exception.MessageText, StringComparison.Ordinal);
    }

    // The installation check refuses a seeded installation by design, so only the directory policies are verified here.
    private static async Task VerifyDirectoryAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var connection = await database.CreateRuntimeDataSource().OpenConnectionAsync();
        await RuntimeDatabaseVerifier.VerifyDirectoryAsync(connection, CancellationToken.None);
    }

    private static string[] Json(object? value)
    {
        using var document = JsonDocument.Parse(value as string ?? JsonSerializer.Serialize(value));
        return document.RootElement.EnumerateObject().Select(p => p.Name + "=" + p.Value.ToString())
            .Order(StringComparer.Ordinal).ToArray();
    }

    private WorkspaceSupportGrantService Service(MyProjectDbContext db, Guid? session = null) =>
        Service(db, _operator, session ?? _sessionId, Stamp);

    private WorkspaceSupportGrantService PeerService(MyProjectDbContext db) => Service(db, _peer, _peerSessionId, PeerStamp);

    private WorkspaceSupportGrantService Service(MyProjectDbContext db, Guid userId, Guid sessionId, string stamp)
    {
        var http = new DefaultHttpContext();
        http.Features.Set(new ValidatedSession(userId, sessionId, HashHelper.Sha256(stamp)));
        return new WorkspaceSupportGrantService(db, new PlatformOperatorGuard(db), _clock,
            new HttpContextAccessor { HttpContext = http });
    }

    /// <summary>The database clock, the only clock that grant instants follow.</summary>
    private static async Task<DateTime> DatabaseNowAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var admin = Admin(database);
        return await admin.Database.SqlQuery<DateTime>($"""SELECT statement_timestamp() AS "Value" """).SingleAsync();
    }

    /// <summary>
    /// Moves every open grant, with its fixed lifetime, <paramref name="by"/> into the past: the passage of time for
    /// deadlines that follow the database clock.
    /// </summary>
    private static Task AgeGrantsAsync(PostgresRestrictedRoleDatabase database, TimeSpan by) =>
        ExecuteAsync(database, $"""
            UPDATE auth."WorkspaceSupportGrants"
            SET "StartedAt" = "StartedAt" - interval '{(int)by.TotalSeconds} seconds',
                "ExpiresAt" = "ExpiresAt" - interval '{(int)by.TotalSeconds} seconds'
            WHERE "EndedAt" IS NULL
            """);

    /// <summary>
    /// Runs <paramref name="sql"/> as the restricted runtime login in its own transaction and returns the database
    /// error, or <c>null</c> when it succeeded. Commits only when asked, so a refused or probing write leaves nothing.
    /// </summary>
    private static async Task<PostgresException?> TryRuntimeAsync(NpgsqlDataSource runtime, string sql, bool commit)
    {
        await using var connection = await runtime.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        try
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync();
        }
        catch (PostgresException exception)
        {
            return exception;
        }

        if (commit)
        {
            await transaction.CommitAsync();
        }

        return null;
    }

    /// <summary>Moves a session's original sign-in to now: a new session after a fresh sign-in in production.</summary>
    private Task RefreshProofAsync(PostgresRestrictedRoleDatabase database, Guid sessionId)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        return ExecuteAsync(database, $"""
            UPDATE auth."Sessions" SET "CreatedAt" = '{now:O}', "VerifiedSignInAt" = '{now:O}' WHERE "Id" = '{sessionId}'
            """);
    }

    private string LockSql(Guid userId)
    {
        var lockId = Guid.NewGuid();
        return $"""
            INSERT INTO audit."AuditEvents" ("Id", "Action", "UserId", "TargetEntityType", "TargetEntityId", "CreatedAt")
            VALUES ('{lockId}', 'AdminLockUser', '{_owner}', 'User', '{userId}', '{_clock.GetUtcNow().UtcDateTime:O}');
            INSERT INTO auth."AdministrativeLocks" ("UserId", "LockId") VALUES ('{userId}', '{lockId}');
            INSERT INTO auth."OwnershipRevocations" ("UserId", "LockId") VALUES ('{userId}', '{lockId}');
            """;
    }

    private async Task RevokeOwnershipAsync(PostgresRestrictedRoleDatabase database, Guid userId)
    {
        var lockId = Guid.NewGuid();
        await ExecuteAsync(database, $"""
            INSERT INTO audit."AuditEvents" ("Id", "Action", "UserId", "TargetEntityType", "TargetEntityId", "CreatedAt")
            VALUES ('{lockId}', 'AdminLockUser', '{_owner}', 'User', '{userId}', '{_clock.GetUtcNow().UtcDateTime:O}');
            INSERT INTO auth."OwnershipRevocations" ("UserId", "LockId") VALUES ('{userId}', '{lockId}');
            """);
    }

    /// <summary>
    /// Two eligible operators, each with a session verified a minute ago, and a second session of the first operator.
    /// The active default workspace has a recoverable owner, a member with a role and a permission. A second active
    /// workspace has one membership of its own, and a pending workspace has none.
    /// </summary>
    /// <param name="installation">The installation's multiple workspace mode, or <c>null</c> for legacy (no record).</param>
    private async Task<PostgresRestrictedRoleDatabase> SeedAsync(bool? installation = true)
    {
        var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        try
        {
            await using var db = Admin(database);
            var now = _clock.GetUtcNow().UtcDateTime;
            UserSession Session(Guid id, Guid userId) => new()
            {
                Id = id,
                UserId = userId,
                CreatedAt = now.AddMinutes(-1),
                ExpiresAt = now.AddDays(7),
                IsPersistent = false,
                VerifiedSignInAt = now.AddMinutes(-1)
            };
            db.AddRange(
                new ApplicationUser { Id = _operator, UserName = "operator", EmailConfirmed = true, SecurityStamp = Stamp },
                new ApplicationUser { Id = _peer, UserName = "peer", EmailConfirmed = true, SecurityStamp = PeerStamp },
                new ApplicationUser { Id = _owner, UserName = "owner", EmailConfirmed = true, SecurityStamp = "owner" },
                new ApplicationUser { Id = _member, UserName = "member", EmailConfirmed = true, SecurityStamp = "member" },
                Session(_sessionId, _operator),
                Session(_otherSessionId, _operator),
                Session(_peerSessionId, _peer),
                new Workspace { Id = _default, Name = "Default", Status = WorkspaceStatus.Active },
                new Workspace { Id = _second, Name = "Second", Status = WorkspaceStatus.Active },
                new Workspace { Id = _pending, Name = "Pending", Status = WorkspaceStatus.Pending },
                new WorkspaceMembership { TenantId = _default, Id = Guid.NewGuid(), UserId = _owner, IsOwner = true },
                new WorkspaceMembership { TenantId = _default, Id = _memberMembershipId, UserId = _member },
                new WorkspaceMembership { TenantId = _second, Id = Guid.NewGuid(), UserId = _owner, IsOwner = true },
                new WorkspaceRole { TenantId = _default, Id = _roleId, Name = "Support", NormalizedName = "SUPPORT", Rank = 1 },
                new WorkspaceRoleAssignment { TenantId = _default, MembershipId = _memberMembershipId, RoleId = _roleId },
                new WorkspaceRolePermission { TenantId = _default, RoleId = _roleId, Permission = "roles.view" });
            var roleId = TestRoles.AddOperatorRole(db, _operator);
            db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _peer, RoleId = roleId });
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
        IInterceptor? interceptor = null)
    {
        var runtime = database.CreateRuntimeDataSource(o => o.NoResetOnClose = reuseScope);
        var options = new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(runtime, npgsql => npgsql.EnableRetryOnFailure());
        if (interceptor is not null)
        {
            options.AddInterceptors(interceptor);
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

    /// <summary>Row counts the restricted login sees in every workspace table under <paramref name="scope"/>.</summary>
    private static async Task<Dictionary<string, long>> CountAsync(NpgsqlDataSource runtime, bool readOnly, string scope)
    {
        string[] tables =
        [
            """auth."Workspaces" """, """auth."WorkspaceMemberships" """, """auth."WorkspaceRoles" """,
            """auth."WorkspaceRoleAssignments" """, """auth."WorkspaceRolePermissions" """,
            """auth."WorkspaceOwnerOffers" """, """auth."WorkspaceInvitations" """, """audit."WorkspaceAuditEvents" """,
            """auth."AssistantWorkspaceUsage" """, """auth."AssistantWorkspacePolicies" """,
            """auth."AssistantWorkspaceKeys" """, """auth."AssistantFundingUsage" """,
            """auth."WorkspaceConversations" """, """auth."WorkspaceExchanges" """
        ];
        await using var connection = await runtime.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        if (readOnly)
        {
            await using var setReadOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction);
            await setReadOnly.ExecuteNonQueryAsync();
        }
        await using (var bind = new NpgsqlCommand(scope, connection, transaction))
        {
            await bind.ExecuteNonQueryAsync();
        }

        var counts = new Dictionary<string, long>();
        foreach (var table in tables)
        {
            await using var count = new NpgsqlCommand($"SELECT count(*) FROM {table}", connection, transaction);
            counts[table.Split('"')[1]] = (long)(await count.ExecuteScalarAsync())!;
        }

        await transaction.RollbackAsync();
        return counts;
    }

    private static async Task<List<Guid>> VisibleWorkspacesAsync(NpgsqlDataSource runtime, string scope)
    {
        await using var connection = await runtime.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var bind = new NpgsqlCommand($"SET TRANSACTION READ ONLY; {scope}", connection, transaction))
        {
            await bind.ExecuteNonQueryAsync();
        }

        await using var command = new NpgsqlCommand("""SELECT "Id" FROM auth."Workspaces" """, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<Guid>();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    /// <summary>Every row a support grant change can write, as committed.</summary>
    private static async Task<string> SnapshotAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var db = Admin(database);
        var grants = await db.Set<WorkspaceSupportGrant>().OrderBy(g => g.Id)
            .Select(g => g.Id + ":" + g.OperatorUserId + g.EndedAt + g.EndReason).ToListAsync();
        var workspaces = await db.Set<Workspace>().OrderBy(w => w.Id).Select(w => w.Id + w.Name + w.Status).ToListAsync();
        var members = await db.Set<WorkspaceMembership>().OrderBy(m => m.Id)
            .Select(m => m.Id + ":" + m.UserId + m.IsOwner + m.IsSuspended).ToListAsync();
        var audit = await db.AuditEvents.OrderBy(e => e.Id).Select(e => e.Id + e.Action).ToListAsync();
        return string.Join("|", grants.Concat(workspaces).Concat(members).Concat(audit));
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

        Assert.Fail("The change never waited for the held lock.");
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

    /// <summary>Fails the first audit insert as transient, so the execution strategy retries the whole attempt.</summary>
    private sealed class FailFirstAuditInsert : DbCommandInterceptor
    {
        public int Inserts { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("INSERT INTO audit.\"AuditEvents\"", StringComparison.Ordinal) && ++Inserts == 1
                ? throw new PostgresException("Retry the change", "ERROR", "ERROR", PostgresErrorCodes.SerializationFailure)
                : ValueTask.FromResult(result);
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

    /// <summary>Fails every audit insert with a non-transient error, as a constraint violation would.</summary>
    private sealed class FailAuditInsert : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("INSERT INTO audit.\"AuditEvents\"", StringComparison.Ordinal)
                ? throw new PostgresException("Audit unavailable", "ERROR", "ERROR", PostgresErrorCodes.CheckViolation)
                : ValueTask.FromResult(result);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("INSERT INTO audit.\"AuditEvents\"", StringComparison.Ordinal)
                ? throw new PostgresException("Audit unavailable", "ERROR", "ERROR", PostgresErrorCodes.CheckViolation)
                : ValueTask.FromResult(result);
    }
}
