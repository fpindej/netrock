using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Caching.Constants;
using MyProject.Application.Cookies;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Email;
using MyProject.Application.Identity.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Admin.Services;
using MyProject.Infrastructure.Features.Authentication.Configurations;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Telemetry;
using MyProject.Shared;
using Npgsql;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Peer recovery of a locked platform operator against a real PostgreSQL database. The target is locked through
/// account administration, so its sessions are really revoked. Every check runs after the gate and row locks, so
/// authority, session and lock changes committed while the recovery waited decide its outcome, and the release, lockout
/// reset and audit receipt commit together or not at all.
/// </summary>
public sealed class PlatformOperatorRecoveryPostgresTests : IDisposable
{
    private const string OriginalStamp = "original-stamp";
    private const string TargetRefreshToken = "target-refresh-token";
    private const string ActorRefreshToken = "actor-refresh-token";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly Guid _actorId = Guid.NewGuid();
    private readonly Guid _actorSessionId = Guid.NewGuid();
    private readonly Guid _peerId = Guid.NewGuid();
    private readonly Guid _peerSessionId = Guid.NewGuid();
    private readonly Guid _targetId = Guid.NewGuid();
    private readonly Guid _targetSessionId = Guid.NewGuid();
    private readonly Guid _lockerId = Guid.NewGuid();
    private readonly TestMeterFactory _meterFactory = new();
    private Guid _operatorRoleId;
    private Guid _lockId;

    public void Dispose() => _meterFactory.Dispose();

    [PostgresFact]
    public async Task Recover_FreshPeer_ReleasesTheLockOnceAndKeepsOldSessionsRevoked()
    {
        await using var database = await SeedAsync();
        string lockedStamp;
        await using (var before = database.CreateContext())
        {
            lockedStamp = (await before.Users.SingleAsync(u => u.Id == _targetId)).SecurityStamp!;
        }

        var cache = Substitute.For<HybridCache>();
        Result result;
        await using (var context = database.CreateContext())
        {
            result = await CreateService(context, cache: cache).RecoverAsync(_targetId, _lockId);
        }

        Assert.True(result.IsSuccess);
        await cache.Received(1).RemoveAsync(CacheKeys.User(_targetId), CancellationToken.None);
        await using var verify = database.CreateContext();
        Assert.Empty(await verify.Set<AdministrativeLock>().ToListAsync());
        Assert.Equal(_lockId, (await verify.Set<OwnershipRevocation>().SingleAsync(r => r.UserId == _targetId)).LockId);
        var target = await verify.Users.SingleAsync(u => u.Id == _targetId);
        Assert.Null(target.LockoutEnd);
        Assert.Equal(0, target.AccessFailedCount);
        // Nothing of the old sign-in comes back: the stamp stays rotated and every old credential stays revoked
        Assert.Equal(lockedStamp, target.SecurityStamp);
        Assert.NotNull((await verify.Set<UserSession>().SingleAsync(s => s.Id == _targetSessionId)).RevokedAt);
        Assert.All(await verify.RefreshTokens.Where(t => t.UserId == _targetId).ToListAsync(),
            t => Assert.True(t.IsInvalidated));
        // The lock event stays as the incident's permanent record, joined by exactly one recovery receipt
        Assert.True(await verify.AuditEvents.AnyAsync(e => e.Id == _lockId && e.Action == AuditActions.AdminLockUser));
        await AssertRecoveredOnceByAsync(database, _actorId);
        Assert.True(await verify.TrySaveIssuedAsync(target, NewToken(_targetId), _clock.GetUtcNow()));
    }

    [PostgresTheory]
    [InlineData("""DELETE FROM auth."OwnershipRevocations" WHERE "UserId" = @id""")]
    [InlineData("""UPDATE audit."AuditEvents" SET "TargetEntityId" = NULL WHERE "TargetEntityId" = @id""")]
    [InlineData("""UPDATE auth."Users" SET "EmailConfirmed" = false WHERE "Id" = @id""")]
    [InlineData("""UPDATE auth."Users" SET "InvitedAt" = now() WHERE "Id" = @id""")]
    public async Task Recover_IncompleteIncidentOrUnverifiedTarget_IsNeitherListedNorReleased(string change)
    {
        await using var database = await SeedAsync();
        await ExecuteAsync(database, change, ("id", _targetId));
        await using var context = database.CreateContext();
        var service = CreateService(context);
        var listed = await service.GetLockedOperatorsAsync();
        Assert.True(listed.IsSuccess);
        Assert.Empty(listed.Value);
        Assert.Equal(ErrorMessages.OperatorRecovery.LockNotFound, (await service.RecoverAsync(_targetId, _lockId)).Error);
        await AssertStillLockedAsync(database);
    }

    [PostgresFact]
    public async Task Recover_OldRefreshTokenAfterRecovery_StaysRejected()
    {
        await using var database = await SeedAsync();
        await using (var context = database.CreateContext())
        {
            Assert.True((await CreateService(context).RecoverAsync(_targetId, _lockId)).IsSuccess);
        }

        await using var refresh = database.CreateContext();
        var refreshed = await CreateTokenSessionService(refresh)
            .RefreshTokenAsync(TargetRefreshToken, useCookies: false, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenInvalidated, refreshed.Error);
    }

    [PostgresTheory]
    [InlineData(0, true)]
    [InlineData(15 * 60 * 1_000_000L - 1, true)]
    [InlineData(15 * 60 * 1_000_000L, false)]
    [InlineData(20 * 60 * 1_000_000L, false)]
    public async Task Recover_ProofAge_IsAcceptedOnlyStrictlyBelowFifteenMinutes(long ageMicroseconds, bool accepted)
    {
        await using var database = await SeedAsync(actorProofAge: TimeSpan.Zero);
        _clock.Advance(TimeSpan.FromMicroseconds(ageMicroseconds));

        Result result;
        await using (var context = database.CreateContext())
        {
            result = await CreateService(context).RecoverAsync(_targetId, _lockId);
        }

        if (accepted)
        {
            Assert.True(result.IsSuccess);
            await AssertRecoveredOnceByAsync(database, _actorId);
        }
        else
        {
            Assert.Equal(ErrorMessages.OperatorRecovery.ReauthenticationRequired, result.Error);
            Assert.Equal(ErrorType.Forbidden, result.ErrorType);
            await AssertStillLockedAsync(database);
        }
    }

    [PostgresFact]
    public async Task Recover_SessionWithoutProof_RequiresReauthentication()
    {
        // An external sign-in, or a session saved before proof was recorded
        await using var database = await SeedAsync(actorProofAge: null);

        await using var context = database.CreateContext();
        var result = await CreateService(context).RecoverAsync(_targetId, _lockId);

        Assert.Equal(ErrorMessages.OperatorRecovery.ReauthenticationRequired, result.Error);
        await AssertStillLockedAsync(database);
    }

    [PostgresFact]
    public async Task Recover_AfterRefreshingAStaleSession_StillRequiresReauthentication()
    {
        await using var database = await SeedAsync(actorProofAge: TimeSpan.FromMinutes(20));

        await using (var refresh = database.CreateContext())
        {
            var refreshed = await CreateTokenSessionService(refresh)
                .RefreshTokenAsync(ActorRefreshToken, useCookies: false, CancellationToken.None);
            Assert.True(refreshed.IsSuccess);
        }

        await using var context = database.CreateContext();
        var result = await CreateService(context).RecoverAsync(_targetId, _lockId);

        Assert.Equal(ErrorMessages.OperatorRecovery.ReauthenticationRequired, result.Error);
        await AssertStillLockedAsync(database);
    }

    [PostgresFact]
    public async Task Recover_ProofExpiresWhileWaitingForTheGate_RequiresReauthentication()
    {
        await using var database = await SeedAsync(actorProofAge: TimeSpan.FromMinutes(14));

        var result = await RecoverWhileGateHeldAsync(database, async _ =>
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            await Task.CompletedTask;
        });

        Assert.Equal(ErrorMessages.OperatorRecovery.ReauthenticationRequired, result.Error);
        await AssertStillLockedAsync(database);
    }

    [PostgresFact]
    public async Task Recover_ActorDemotedWhileWaiting_IsNotEligible()
    {
        await using var database = await SeedAsync();

        var result = await RecoverWhileGateHeldAsync(database, gate => gate.ExecuteAsync(
            """DELETE FROM auth."UserRoles" WHERE "UserId" = @id""", ("id", _actorId)));

        Assert.Equal(ErrorMessages.OperatorRecovery.NotEligible, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await AssertStillLockedAsync(database);
    }

    [PostgresFact]
    public async Task Recover_ActorLockedWhileWaiting_IsNotEligible()
    {
        await using var database = await SeedAsync();
        var incident = Guid.NewGuid();

        var result = await RecoverWhileGateHeldAsync(database, async gate =>
        {
            await InsertLockEventAsync(gate, incident, _actorId);
            await gate.ExecuteAsync("""INSERT INTO auth."AdministrativeLocks" ("UserId", "LockId") VALUES (@user, @lock)""",
                ("user", _actorId), ("lock", incident));
        });

        Assert.Equal(ErrorMessages.OperatorRecovery.NotEligible, result.Error);
        await AssertStillLockedAsync(database);
    }

    [PostgresFact]
    public async Task Recover_ActorSessionRevokedWhileWaiting_IsUnauthenticated()
    {
        await using var database = await SeedAsync();

        var result = await RecoverWhileGateHeldAsync(database, gate => gate.ExecuteAsync(
            """UPDATE auth."Sessions" SET "RevokedAt" = now() WHERE "Id" = @id""", ("id", _actorSessionId)));

        Assert.Equal(ErrorMessages.Auth.NotAuthenticated, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
        await AssertStillLockedAsync(database);
    }

    [PostgresFact]
    public async Task Recover_ActorStampRotatedWhileWaiting_IsUnauthenticated()
    {
        await using var database = await SeedAsync();

        var result = await RecoverWhileGateHeldAsync(database, gate => gate.ExecuteAsync(
            """UPDATE auth."Users" SET "SecurityStamp" = 'rotated' WHERE "Id" = @id""", ("id", _actorId)));

        Assert.Equal(ErrorMessages.Auth.NotAuthenticated, result.Error);
        await AssertStillLockedAsync(database);
    }

    [PostgresFact]
    public async Task Recover_TargetRelockedWhileWaiting_LeavesTheLaterLock()
    {
        await using var database = await SeedAsync();
        var later = Guid.NewGuid();

        var result = await RecoverWhileGateHeldAsync(database, async gate =>
        {
            await InsertLockEventAsync(gate, later, _targetId);
            await gate.ExecuteAsync("""UPDATE auth."AdministrativeLocks" SET "LockId" = @lock WHERE "UserId" = @user""",
                ("user", _targetId), ("lock", later));
        });

        Assert.Equal(ErrorMessages.OperatorRecovery.LockNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
        await AssertStillLockedAsync(database, later);
    }

    [PostgresFact]
    public async Task Recover_TargetDemotedWhileWaiting_IsNotAnOrdinaryUnlock()
    {
        await using var database = await SeedAsync();

        var result = await RecoverWhileGateHeldAsync(database, gate => gate.ExecuteAsync(
            """DELETE FROM auth."UserRoles" WHERE "UserId" = @id""", ("id", _targetId)));

        Assert.Equal(ErrorMessages.OperatorRecovery.LockNotFound, result.Error);
        await AssertStillLockedAsync(database);
    }

    [PostgresFact]
    public async Task Recover_Self_IsRefused()
    {
        await using var database = await SeedAsync();

        await using var context = database.CreateContext();
        var result = await CreateService(context, _targetId).RecoverAsync(_targetId, _lockId);

        Assert.Equal(ErrorMessages.OperatorRecovery.SelfAction, result.Error);
        await AssertStillLockedAsync(database);
    }

    [PostgresTheory]
    [InlineData("""UPDATE auth."Users" SET "EmailConfirmed" = false WHERE "Id" = @id""")]
    [InlineData("""UPDATE auth."Users" SET "InvitedAt" = now() WHERE "Id" = @id""")]
    [InlineData("""DELETE FROM auth."UserRoles" WHERE "UserId" = @id""")]
    public async Task Recover_IneligibleActor_IsRefusedBeforeTheTargetIsRead(string change)
    {
        await using var database = await SeedAsync();
        await ExecuteAsync(database, change, ("id", _actorId));

        await using var context = database.CreateContext();
        // Even an unknown lock reveals nothing to an ineligible caller
        var result = await CreateService(context).RecoverAsync(_targetId, Guid.NewGuid());

        Assert.Equal(ErrorMessages.OperatorRecovery.NotEligible, result.Error);
        await AssertStillLockedAsync(database);
    }

    [PostgresFact]
    public async Task Recover_ActorUnderSignInThrottle_StillRecovers()
    {
        // Failed sign-ins by anyone who knows the address must not block recovery
        await using var database = await SeedAsync();
        await ExecuteAsync(database, """
            UPDATE auth."Users" SET "LockoutEnd" = @until, "AccessFailedCount" = 5 WHERE "Id" = @id
            """, ("id", _actorId), ("until", _clock.GetUtcNow().AddMinutes(5)));

        await using var context = database.CreateContext();
        Assert.True((await CreateService(context).RecoverAsync(_targetId, _lockId)).IsSuccess);
        await AssertRecoveredOnceByAsync(database, _actorId);
    }

    [PostgresFact]
    public async Task Recover_TenantRoleHolderWithUsersManage_IsNotEligible()
    {
        await using var database = await SeedAsync();
        await using (var setup = database.CreateContext())
        {
            await setup.UserRoles.Where(r => r.UserId == _actorId).ExecuteDeleteAsync();
            TestRoles.SeedPlatformAssigned(setup, _actorId, "Support", AppPermissions.PlatformUsers.Manage, AppPermissions.PlatformUsers.View);
        }

        await using var context = database.CreateContext();
        var result = await CreateService(context).RecoverAsync(_targetId, _lockId);

        Assert.Equal(ErrorMessages.OperatorRecovery.NotEligible, result.Error);
        await AssertStillLockedAsync(database);
    }

    [PostgresFact]
    public async Task Recover_LockedUserWithoutOperatorRole_IsNotAnOrdinaryUnlock()
    {
        await using var database = await SeedAsync();
        await ExecuteAsync(database, """DELETE FROM auth."UserRoles" WHERE "UserId" = @id""", ("id", _targetId));

        await using var context = database.CreateContext();
        var result = await CreateService(context).RecoverAsync(_targetId, _lockId);

        Assert.Equal(ErrorMessages.OperatorRecovery.LockNotFound, result.Error);
        await AssertStillLockedAsync(database);
    }

    [PostgresFact]
    public async Task Recover_ForgedTokenStamp_IsUnauthenticated()
    {
        await using var database = await SeedAsync();

        await using var context = database.CreateContext();
        var result = await CreateService(context, stamp: "forged").RecoverAsync(_targetId, _lockId);

        Assert.Equal(ErrorMessages.Auth.NotAuthenticated, result.Error);
        await AssertStillLockedAsync(database);
    }

    [PostgresFact]
    public async Task Recover_SessionOfAnotherAccount_IsUnauthenticated()
    {
        await using var database = await SeedAsync();

        await using var context = database.CreateContext();
        var result = await CreateService(context, sessionId: _peerSessionId).RecoverAsync(_targetId, _lockId);

        Assert.Equal(ErrorMessages.Auth.NotAuthenticated, result.Error);
        await AssertStillLockedAsync(database);
    }

    [PostgresFact]
    public async Task Recover_WithoutValidatedSession_IsUnauthenticatedAndReadsNothing()
    {
        await using var database = await SeedAsync();

        await using var context = database.CreateContext();
        var service = new PlatformOperatorRecoveryService(context, new PlatformOperatorGuard(context),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() }, Substitute.For<HybridCache>(), _clock,
            NullLogger<PlatformOperatorRecoveryService>.Instance);

        Assert.Equal(ErrorMessages.Auth.NotAuthenticated, (await service.RecoverAsync(_targetId, _lockId)).Error);
        Assert.Equal(ErrorMessages.Auth.NotAuthenticated, (await service.GetLockedOperatorsAsync()).Error);
        await AssertStillLockedAsync(database);
    }

    [PostgresFact]
    public async Task Recover_Replayed_IsRefusedAndAuditedOnce()
    {
        await using var database = await SeedAsync();
        await using (var context = database.CreateContext())
        {
            Assert.True((await CreateService(context).RecoverAsync(_targetId, _lockId)).IsSuccess);
        }

        await using (var context = database.CreateContext())
        {
            Assert.Equal(ErrorMessages.OperatorRecovery.LockNotFound,
                (await CreateService(context).RecoverAsync(_targetId, _lockId)).Error);
        }

        await AssertRecoveredOnceByAsync(database, _actorId);
    }

    [PostgresFact]
    public async Task Recover_TwoPeersAtOnce_ReleasesTheLockExactlyOnce()
    {
        await using var database = await SeedAsync();
        var hold = new HeldCommit();
        await using var first = database.CreateContext(hold);
        await using var second = database.CreateContext();
        Task<Result>? winner = null;
        Task<Result>? loser = null;
        try
        {
            winner = CreateService(first).RecoverAsync(_targetId, _lockId);
            await hold.Reached.WaitAsync(Timeout);

            loser = CreateService(second, _peerId, _peerSessionId).RecoverAsync(_targetId, _lockId);
            await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
            Assert.False(loser.IsCompleted);

            hold.Release();
            Assert.True((await winner.WaitAsync(Timeout)).IsSuccess);
            Assert.Equal(ErrorMessages.OperatorRecovery.LockNotFound, (await loser.WaitAsync(Timeout)).Error);
        }
        finally
        {
            hold.Release();
            await SettleAsync(winner, loser);
        }

        await AssertRecoveredOnceByAsync(database, _actorId);
    }

    [PostgresFact]
    public async Task Recover_ActorRefreshWhileRecoveryHoldsItsLocks_IsNotBlocked()
    {
        await using var database = await SeedAsync();
        var hold = new HeldCommit();
        await using var recoveryContext = database.CreateContext(hold);
        await using var refresh = database.CreateContext();
        Task<Result>? recovery = null;
        try
        {
            recovery = CreateService(recoveryContext).RecoverAsync(_targetId, _lockId);
            await hold.Reached.WaitAsync(Timeout);

            // The actor's own refresh shares the session lock and needs only a key-share lock on the account
            var refreshed = await CreateTokenSessionService(refresh)
                .RefreshTokenAsync(ActorRefreshToken, useCookies: false, CancellationToken.None)
                .WaitAsync(Timeout);
            Assert.True(refreshed.IsSuccess);

            hold.Release();
            Assert.True((await recovery.WaitAsync(Timeout)).IsSuccess);
        }
        finally
        {
            hold.Release();
            await SettleAsync(recovery);
        }

        await AssertRecoveredOnceByAsync(database, _actorId);
    }

    [PostgresFact]
    public async Task RevokeActorSessions_WhileRecoveryHoldsItsLocks_WaitsAndCompletesAfterIt()
    {
        await using var database = await SeedAsync();
        var hold = new HeldCommit();
        await using var recoveryContext = database.CreateContext(hold);
        await using var revokeContext = database.CreateContext();
        Task<Result>? recovery = null;
        Task? revocation = null;
        try
        {
            recovery = CreateService(recoveryContext).RecoverAsync(_targetId, _lockId);
            await hold.Reached.WaitAsync(Timeout);

            revocation = revokeContext.RevokeUserSessionsAsync(_actorId, Substitute.For<HybridCache>(), _clock,
                NullLogger.Instance);
            await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
            Assert.False(revocation.IsCompleted);

            hold.Release();
            Assert.True((await recovery.WaitAsync(Timeout)).IsSuccess);
            await revocation.WaitAsync(Timeout);
        }
        finally
        {
            hold.Release();
            await SettleAsync(recovery, revocation);
        }

        await using var verify = database.CreateContext();
        Assert.NotNull((await verify.Set<UserSession>().SingleAsync(s => s.Id == _actorSessionId)).RevokedAt);
        await AssertRecoveredOnceByAsync(database, _actorId);
    }

    [PostgresFact]
    public async Task Recover_AuditFails_RollsEverythingBack()
    {
        await using var database = await SeedAsync();
        await ExecuteAsync(database,
            """ALTER TABLE audit."AuditEvents" ADD CHECK ("Action" <> 'AdminRecoverPlatformOperator')""");

        await using (var context = database.CreateContext())
        {
            await Assert.ThrowsAsync<DbUpdateException>(() => CreateService(context).RecoverAsync(_targetId, _lockId));
        }

        await AssertStillLockedAsync(database);
    }

    [PostgresFact]
    public async Task Recover_LostCommitAcknowledgement_CompletesOnce()
    {
        await using var database = await SeedAsync();
        var lostAcknowledgement = new FailFirstCommitAfterSuccessInterceptor();

        Result result;
        await using (var context = database.CreateContext(lostAcknowledgement))
        {
            result = await CreateService(context).RecoverAsync(_targetId, _lockId);
        }

        Assert.True(lostAcknowledgement.Fired);
        Assert.True(result.IsSuccess);
        await AssertRecoveredOnceByAsync(database, _actorId);
    }

    [PostgresFact]
    public async Task Recover_LostAcknowledgementThenRelockedAndActorDemoted_ReportsItsOwnCommitAndKeepsTheLaterLock()
    {
        await using var database = await SeedAsync();
        // The recovery commits, the target is locked again and the actor loses the operator role, and only then is
        // the commit reported as failed: the retry must recognise its receipt instead of deciding again
        var lostAcknowledgement = new FailFirstCommitAfterSuccessInterceptor(async () =>
        {
            await using var other = database.CreateContext();
            Assert.True((await CreateLocker(other).LockUserAsync(_lockerId, _targetId)).IsSuccess);
            await other.UserRoles.Where(r => r.UserId == _actorId).ExecuteDeleteAsync();
        });

        Result result;
        await using (var context = database.CreateContext(lostAcknowledgement))
        {
            result = await CreateService(context).RecoverAsync(_targetId, _lockId);
        }

        Assert.True(lostAcknowledgement.Fired);
        Assert.True(result.IsSuccess);
        await AssertRecoveredOnceByAsync(database, _actorId);
        await using var verify = database.CreateContext();
        Assert.NotEqual(_lockId, (await verify.Set<AdministrativeLock>().SingleAsync(l => l.UserId == _targetId)).LockId);
    }

    [PostgresFact]
    public async Task Recover_CommitOutcomeUnknown_EvictsTheCacheAndRethrows()
    {
        await using var database = await SeedAsync();
        var cache = Substitute.For<HybridCache>();
        var lost = new InvalidOperationException("commit outcome unavailable");
        var interruption = new FailFirstCommitAfterSuccessInterceptor(() => throw lost);

        await using (var context = database.CreateContext(interruption))
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CreateService(context, cache: cache).RecoverAsync(_targetId, _lockId));
            Assert.Same(lost, error);
        }

        await cache.Received(1).RemoveAsync(CacheKeys.User(_targetId), CancellationToken.None);
        await AssertRecoveredOnceByAsync(database, _actorId);
    }

    [PostgresFact]
    public async Task Recover_GateHeldPastTheLockTimeout_ReportsBusyAndChangesNothing()
    {
        await using var database = await SeedAsync();
        Result result;
        var gate = await GateHolder.TakeAsync(database);
        try
        {
            await using var context = database.CreateContext();
            result = await CreateService(context).RecoverAsync(_targetId, _lockId).WaitAsync(Timeout);
        }
        finally
        {
            await gate.DisposeAsync();
        }

        Assert.Equal(ErrorMessages.Admin.AccountChangeBusy, result.Error);
        Assert.Equal(ErrorType.Conflict, result.ErrorType);
        await AssertStillLockedAsync(database);
    }

    [PostgresFact]
    public async Task OrdinaryUnlock_OfALockedOperator_StaysDenied()
    {
        await using var database = await SeedAsync();

        await using var context = database.CreateContext();
        var result = await CreateLocker(context).UnlockUserAsync(_lockerId, _targetId);

        Assert.Equal(ErrorMessages.Admin.OperatorUnlockRequiresRecovery, result.Error);
        await AssertStillLockedAsync(database);
    }

    [PostgresFact]
    public async Task GetLockedOperators_EligibleActor_ListsOnlyOtherLockedOperatorsWithTheirCurrentLock()
    {
        await using var database = await SeedAsync();
        // A locked account without an operator role is an ordinary unlock and is not listed
        await using (var setup = database.CreateContext())
        {
            Assert.True((await CreateLocker(setup).LockUserAsync(_lockerId, _peerId)).IsSuccess);
            await setup.UserRoles.Where(r => r.UserId == _peerId).ExecuteDeleteAsync();
        }

        await using var context = database.CreateContext();
        var result = await CreateService(context).GetLockedOperatorsAsync();

        Assert.True(result.IsSuccess);
        var locked = Assert.Single(result.Value);
        Assert.Equal(_targetId, locked.UserId);
        Assert.Equal(_lockId, locked.LockId);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, locked.LockedAt);
    }

    [PostgresTheory]
    [InlineData(20, "operator_recovery_reauthentication_required")]
    [InlineData(null, "operator_recovery_reauthentication_required")]
    public async Task GetLockedOperators_WithoutFreshProof_RevealsNothing(int? proofAgeMinutes, string code)
    {
        await using var database = await SeedAsync(actorProofAge: proofAgeMinutes is { } minutes
            ? TimeSpan.FromMinutes(minutes)
            : null);

        await using var context = database.CreateContext();
        var result = await CreateService(context).GetLockedOperatorsAsync();

        Assert.Equal(code, result.Error?.Code);
    }

    [PostgresFact]
    public async Task GetLockedOperators_NonOperator_IsNotEligible()
    {
        await using var database = await SeedAsync();
        await ExecuteAsync(database, """DELETE FROM auth."UserRoles" WHERE "UserId" = @id""", ("id", _actorId));

        await using var context = database.CreateContext();
        var result = await CreateService(context).GetLockedOperatorsAsync();

        Assert.Equal(ErrorMessages.OperatorRecovery.NotEligible, result.Error);
    }

    /// <summary>
    /// Stores two eligible operators (the actor and a peer, each with a live session and refresh token), a third
    /// operator locked through account administration with one revoked session, and the Admin who locked it. The
    /// operator role sits at rank 0 so the Admin outranks it. The actor's verified sign-in is
    /// <paramref name="actorProofAge"/> old, or absent.
    /// </summary>
    private Task<IdentityPostgresDatabase> SeedAsync() => SeedAsync(TimeSpan.FromMinutes(1));

    private async Task<IdentityPostgresDatabase> SeedAsync(TimeSpan? actorProofAge)
    {
        var database = await IdentityPostgresDatabase.CreateAsync();
        try
        {
            await using var context = database.CreateContext();
            context.Users.AddRange(StoredUser(_actorId), StoredUser(_peerId), StoredUser(_targetId), StoredUser(_lockerId));
            context.AddRange(NewSession(_actorId, _actorSessionId, actorProofAge),
                NewSession(_peerId, _peerSessionId, TimeSpan.FromMinutes(1)),
                NewSession(_targetId, _targetSessionId, TimeSpan.FromMinutes(1)));
            context.RefreshTokens.AddRange(NewToken(_actorId, HashHelper.Sha256(ActorRefreshToken), _actorSessionId),
                NewToken(_targetId, HashHelper.Sha256(TargetRefreshToken), _targetSessionId));
            await context.SaveChangesAsync();
            _operatorRoleId = TestRoles.AddOperatorRole(context, _actorId);
            context.UserRoles.AddRange(new IdentityUserRole<Guid> { UserId = _peerId, RoleId = _operatorRoleId },
                new IdentityUserRole<Guid> { UserId = _targetId, RoleId = _operatorRoleId });
            await context.SaveChangesAsync();
            TestRoles.SeedPlatformAssigned(context, _lockerId, AppRoles.Admin, AppPermissions.PlatformUsers.Manage);

            Assert.True((await CreateLocker(context).LockUserAsync(_lockerId, _targetId)).IsSuccess);
            _lockId = (await context.Set<AdministrativeLock>().AsNoTracking().SingleAsync()).LockId;
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private PlatformOperatorRecoveryService CreateService(MyProjectDbContext context, Guid? actorId = null,
        Guid? sessionId = null, string stamp = OriginalStamp, HybridCache? cache = null)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Features.Set(new ValidatedSession(actorId ?? _actorId,
            sessionId ?? (actorId == _peerId ? _peerSessionId : _actorSessionId), HashHelper.Sha256(stamp)));
        return new PlatformOperatorRecoveryService(context, new PlatformOperatorGuard(context),
            new HttpContextAccessor { HttpContext = httpContext }, cache ?? Substitute.For<HybridCache>(), _clock,
            NullLogger<PlatformOperatorRecoveryService>.Instance);
    }

    private AdminService CreateLocker(MyProjectDbContext context) =>
        AdminLockFixture.Create(context, _clock, Substitute.For<ITemplatedEmailSender>(), new CapturingLogger<AdminService>());

    private TokenSessionService CreateTokenSessionService(MyProjectDbContext context)
    {
        var tokenProvider = Substitute.For<ITokenProvider>();
        tokenProvider.GenerateAccessToken(Arg.Any<ApplicationUser>(), Arg.Any<Guid>(), Arg.Any<AccessTokenWindow>())
            .Returns("access-token");
        tokenProvider.GenerateRefreshToken().Returns(_ => Guid.NewGuid().ToString());
        return new TokenSessionService(tokenProvider, _clock, Substitute.For<ICookieService>(),
            Substitute.For<HybridCache>(), AdminLockFixture.CreateAuthOptions(), context,
            NullLogger<TokenSessionService>.Instance, new AuthenticationMetrics(_meterFactory));
    }

    /// <summary>Starts a recovery while another transaction holds the operator gate, applies the change in that transaction and commits it.</summary>
    private async Task<Result> RecoverWhileGateHeldAsync(IdentityPostgresDatabase database, Func<GateHolder, Task> change)
    {
        await using var context = database.CreateContext();
        var gate = await GateHolder.TakeAsync(database);
        Task<Result>? recovery = null;
        try
        {
            recovery = CreateService(context).RecoverAsync(_targetId, _lockId);
            await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
            Assert.False(recovery.IsCompleted);
            await change(gate);
            await gate.CommitAsync();
            return await recovery.WaitAsync(Timeout);
        }
        finally
        {
            await gate.DisposeAsync();
            await SettleAsync(recovery);
        }
    }

    private async Task InsertLockEventAsync(GateHolder gate, Guid id, Guid targetId) =>
        await gate.ExecuteAsync("""
            INSERT INTO audit."AuditEvents" ("Id", "Action", "UserId", "TargetEntityType", "TargetEntityId", "CreatedAt")
            VALUES (@id, 'AdminLockUser', @locker, 'User', @target, @at)
            """, ("id", id), ("locker", _lockerId), ("target", targetId), ("at", _clock.GetUtcNow().UtcDateTime));

    private static async Task ExecuteAsync(IdentityPostgresDatabase database, string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var context = database.CreateContext();
        await context.Database.ExecuteSqlRawAsync(sql,
            parameters.Select(p => new NpgsqlParameter(p.Name, p.Value)).ToArray<object>());
    }

    private static ApplicationUser StoredUser(Guid id) => new()
    {
        Id = id,
        UserName = $"{id:N}@example.com",
        NormalizedUserName = $"{id:N}@EXAMPLE.COM",
        Email = $"{id:N}@example.com",
        NormalizedEmail = $"{id:N}@EXAMPLE.COM",
        EmailConfirmed = true,
        LockoutEnabled = true,
        SecurityStamp = OriginalStamp
    };

    private UserSession NewSession(Guid userId, Guid sessionId, TimeSpan? proofAge)
    {
        var createdAt = _clock.GetUtcNow().UtcDateTime - (proofAge ?? TimeSpan.FromMinutes(1));
        return new UserSession
        {
            Id = sessionId,
            UserId = userId,
            CreatedAt = createdAt,
            ExpiresAt = _clock.GetUtcNow().UtcDateTime.AddDays(7),
            IsPersistent = false,
            VerifiedSignInAt = proofAge is null ? null : createdAt
        };
    }

    private RefreshToken NewToken(Guid userId, string? hash = null, Guid? sessionId = null) => new()
    {
        Id = Guid.NewGuid(),
        Token = hash ?? HashHelper.Sha256(Guid.NewGuid().ToString()),
        UserId = userId,
        CreatedAt = _clock.GetUtcNow().UtcDateTime,
        ExpiredAt = _clock.GetUtcNow().UtcDateTime.AddDays(7),
        SessionId = sessionId ?? Guid.NewGuid()
    };

    private async Task AssertStillLockedAsync(IdentityPostgresDatabase database, Guid? lockId = null)
    {
        await using var verify = database.CreateContext();
        Assert.Equal(lockId ?? _lockId, (await verify.Set<AdministrativeLock>().SingleAsync(l => l.UserId == _targetId)).LockId);
        Assert.NotNull((await verify.Users.SingleAsync(u => u.Id == _targetId)).LockoutEnd);
        Assert.False(await verify.AuditEvents.AnyAsync(e => e.Action == AuditActions.AdminRecoverPlatformOperator));
    }

    private async Task AssertRecoveredOnceByAsync(IdentityPostgresDatabase database, Guid actorId)
    {
        await using var verify = database.CreateContext();
        var receipt = await verify.AuditEvents.SingleAsync(e => e.Action == AuditActions.AdminRecoverPlatformOperator);
        Assert.Equal(actorId, receipt.UserId);
        Assert.Equal(AuditTargetTypes.User, receipt.TargetEntityType);
        Assert.Equal(_targetId, receipt.TargetEntityId);
        using var metadata = JsonDocument.Parse(receipt.Metadata!);
        Assert.Equal(_lockId, metadata.RootElement.GetProperty("lockId").GetGuid());
        Assert.Equal(AuditAuthorityScopes.Platform, metadata.RootElement.GetProperty("authorityScope").GetString());
    }

    private static async Task SettleAsync(params Task?[] requests)
    {
        foreach (var request in requests)
        {
            if (request is null)
            {
                continue;
            }

            try
            {
                await request.WaitAsync(Timeout);
            }
            catch (Exception)
            {
                // The test already reports the failure that matters
            }
        }
    }

    /// <summary>A transaction outside EF that holds the platform operator gate until it commits or is disposed.</summary>
    private sealed class GateHolder : IAsyncDisposable
    {
        private readonly NpgsqlConnection _connection;
        private readonly NpgsqlTransaction _transaction;

        private GateHolder(NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            _connection = connection;
            _transaction = transaction;
        }

        public static async Task<GateHolder> TakeAsync(IdentityPostgresDatabase database)
        {
            await using var context = database.CreateContext();
            var connection = new NpgsqlConnection(context.Database.GetConnectionString());
            try
            {
                await connection.OpenAsync();
                var holder = new GateHolder(connection, await connection.BeginTransactionAsync());
                await holder.ExecuteAsync(
                    $"LOCK TABLE {AdministrativeLockConfiguration.QualifiedTableName} IN EXCLUSIVE MODE");
                return holder;
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        public async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using var command = new NpgsqlCommand(sql, _connection, _transaction);
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value);
            }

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
