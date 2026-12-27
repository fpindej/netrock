using System.Data.Common;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Caching.Constants;
using MyProject.Application.Cookies;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Application.Features.Email;
using MyProject.Application.Features.Email.Models;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Admin.Services;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Telemetry;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// The admin lock against a real PostgreSQL database: the lockout, the stamp rotation and the revocation of refresh
/// tokens, two-factor challenges and session records commit together or not at all, a lost commit acknowledgement
/// completes once, and a sign-in or refresh that overlaps the lock leaves no live session.
/// </summary>
public sealed class AdminLockPostgresTests : IDisposable
{
    private const string OriginalStamp = "original-stamp";
    private const string TargetEmail = "target@example.com";
    private const string RefreshTokenValue = "refresh-token";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly Guid _callerId = Guid.NewGuid();
    private readonly Guid _targetId = Guid.NewGuid();
    private readonly Guid _targetSessionId = Guid.NewGuid();
    private readonly Guid _callerSessionId = Guid.NewGuid();
    private readonly ITemplatedEmailSender _templatedEmailSender = Substitute.For<ITemplatedEmailSender>();
    private readonly CapturingLogger<AdminService> _logger = new();
    private readonly TestMeterFactory _meterFactory = new();

    public void Dispose() => _meterFactory.Dispose();

    [PostgresFact]
    public async Task Refresh_ActiveIncidentWithUnchangedStampAndLiveSession_RefusesRotation()
    {
        await using var database = await SeedAsync();
        await using var setup = database.CreateContext();
        var id = Guid.NewGuid();
        setup.AuditEvents.Add(new AuditEvent
        {
            Id = id,
            Action = AuditActions.AdminLockUser,
            TargetEntityId = _targetId,
            CreatedAt = _clock.GetUtcNow().UtcDateTime
        });
        setup.Add(new AdministrativeLock { UserId = _targetId, LockId = id });
        await setup.SaveChangesAsync();

        await using var context = database.CreateContext();
        var result = await CreateTokenSessionService(context)
            .RefreshTokenAsync(RefreshTokenValue, useCookies: false, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenInvalidated, result.Error);
        Assert.Single(await context.RefreshTokens.ToListAsync());
    }

    [PostgresFact]
    public async Task UnlockUser_OperatorWithUnreconciledLongLock_RefusesOrdinaryUnlock()
    {
        await using var database = await SeedAsync();
        await using var setup = database.CreateContext();
        TestRoles.AddOperatorRole(setup, _targetId);
        var target = await setup.Users.SingleAsync(u => u.Id == _targetId);
        target.LockoutEnd = _clock.GetUtcNow().AddYears(100);
        await setup.SaveChangesAsync();

        await using var request = database.CreateContext();
        var service = CreateService(request);
        Assert.True((await service.GetUserByIdAsync(_targetId)).Value.RequiresOperatorRecovery);
        var result = await service.UnlockUserAsync(_callerId, _targetId);
        Assert.Equal(ErrorMessages.Admin.OperatorUnlockRequiresRecovery, result.Error);

        await using var verify = database.CreateContext();
        Assert.Equal(target.LockoutEnd, (await verify.Users.SingleAsync(u => u.Id == _targetId)).LockoutEnd);
        Assert.False(await verify.AuditEvents.AnyAsync());
    }

    [PostgresFact]
    public async Task UnlockUser_OperatorWithTemporaryThrottleOnly_ClearsThrottleWithOrdinaryAudit()
    {
        await using var database = await SeedAsync();
        await using var setup = database.CreateContext();
        TestRoles.AddOperatorRole(setup, _targetId);
        var target = await setup.Users.SingleAsync(u => u.Id == _targetId);
        target.LockoutEnd = _clock.GetUtcNow().AddMinutes(5);
        target.AccessFailedCount = 5;
        await setup.SaveChangesAsync();

        await using var request = database.CreateContext();
        Assert.True((await CreateService(request).UnlockUserAsync(_callerId, _targetId)).IsSuccess);

        await using var verify = database.CreateContext();
        var unlocked = await verify.Users.SingleAsync(u => u.Id == _targetId);
        Assert.Null(unlocked.LockoutEnd);
        Assert.Equal(0, unlocked.AccessFailedCount);
        Assert.Equal(AuditActions.AdminUnlockUser, (await verify.AuditEvents.SingleAsync()).Action);
        Assert.False(await verify.Set<AdministrativeLock>().AnyAsync());
    }

    [PostgresFact]
    public async Task UnlockUser_AuditFails_LeavesTheLockAndSessionRevocationIntact()
    {
        await using var database = await SeedAsync();
        await using var setup = database.CreateContext();
        Assert.True((await CreateService(setup).LockUserAsync(_callerId, _targetId)).IsSuccess);

        await using var context = database.CreateContext();
        await context.Database.ExecuteSqlRawAsync(
            """ALTER TABLE audit."AuditEvents" ADD CHECK ("Action" <> 'AdminUnlockUser')""");
        await Assert.ThrowsAsync<DbUpdateException>(() =>
            CreateService(context).UnlockUserAsync(_callerId, _targetId));

        await AssertLockedWithoutLiveSessionAsync(database);
    }

    [PostgresFact]
    public async Task UnlockUser_LostCommitResponseAfterAnotherLock_LeavesNewIncidentAndRevocationsIntact()
    {
        await using var database = await SeedAsync();
        await using var setup = database.CreateContext();
        Assert.True((await CreateService(setup).LockUserAsync(_callerId, _targetId)).IsSuccess);
        var first = await setup.Set<AdministrativeLock>().SingleAsync();
        var interruption = new FailFirstCommitAfterSuccessInterceptor(async () =>
        {
            await using var other = database.CreateContext();
            Assert.True((await CreateService(other).LockUserAsync(_callerId, _targetId)).IsSuccess);
        });

        await using var request = database.CreateContext(interruption);
        Assert.True((await CreateService(request).UnlockUserAsync(_callerId, _targetId)).IsSuccess);

        Assert.True(interruption.Fired);
        await AssertLockedWithoutLiveSessionAsync(database);
        await using var verify = database.CreateContext();
        Assert.NotEqual(first.LockId, (await verify.Set<AdministrativeLock>().SingleAsync()).LockId);
        var receipt = await verify.AuditEvents.SingleAsync(e => e.Action == AuditActions.AdminUnlockUser);
        Assert.Contains(first.LockId.ToString(), receipt.Metadata);
        Assert.Equal(3, await verify.AuditEvents.CountAsync());
    }

    [PostgresFact]
    public async Task SignIn_IdentityTimeoutCleared_DoesNotReleaseAdministrativeLock()
    {
        await using var database = await SeedAsync();
        await using var setup = database.CreateContext();
        Assert.True((await CreateService(setup).LockUserAsync(_callerId, _targetId)).IsSuccess);
        await setup.Users.Where(u => u.Id == _targetId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.LockoutEnd, (DateTimeOffset?)null));

        await using var signIn = database.CreateContext();
        var user = await signIn.Users.SingleAsync(u => u.Id == _targetId);
        Assert.False(await signIn.TrySaveIssuedAsync(user, NewToken(_targetId), _clock.GetUtcNow()));
        Assert.True((await CreateService(setup).UnlockUserAsync(_callerId, _targetId)).IsSuccess);
        await using var verify = database.CreateContext();
        Assert.Empty(await verify.Set<AdministrativeLock>().ToListAsync());
        Assert.NotNull((await verify.Set<UserSession>().SingleAsync(s => s.Id == _targetSessionId)).RevokedAt);
        Assert.True(await verify.TrySaveIssuedAsync(user, NewToken(_targetId), _clock.GetUtcNow()));
    }

    [PostgresFact]
    public async Task LockUser_ChallengeRevocationFails_RollsEverythingBackAndAnnouncesNothing()
    {
        await using var database = await SeedAsync();
        var failure = new FailingCommandInterceptor("\"TwoFactorChallenges\"");

        await using (var context = database.CreateContext(failure))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CreateService(context).LockUserAsync(_callerId, _targetId));
        }

        Assert.True(failure.Fired);
        await using (var verify = database.CreateContext())
        {
            var stored = await verify.Users.SingleAsync(u => u.Id == _targetId);
            Assert.Null(stored.LockoutEnd);
            Assert.Empty(await verify.Set<AdministrativeLock>().ToListAsync());
            Assert.Empty(await verify.Set<OwnershipRevocation>().ToListAsync());
            Assert.Equal(OriginalStamp, stored.SecurityStamp);
            Assert.False((await verify.RefreshTokens.SingleAsync()).IsInvalidated);
            Assert.False((await verify.TwoFactorChallenges.SingleAsync()).IsUsed);
        }

        await AssertNoSessionRecordRevokedAsync(database);
        await AssertAnnouncedAsync(database, 0);
        Assert.DoesNotContain(_logger.Entries, e => e.Message.Contains("has been locked out", StringComparison.Ordinal));

        // The rolled-back attempt leaves nothing behind that would stop a later lock
        await using (var context = database.CreateContext())
        {
            Assert.True((await CreateService(context).LockUserAsync(_callerId, _targetId)).IsSuccess);
        }

        await AssertLockedWithoutLiveSessionAsync(database);
        await AssertAnnouncedAsync(database, 1);
    }

    [PostgresFact]
    public async Task LockUser_TransientFailureBeforeCommit_RetriesAndCompletesOnce()
    {
        await using var database = await SeedAsync();
        var failure = new FailingCommandInterceptor("\"TwoFactorChallenges\"", transient: true);

        await using (var context = database.CreateContext(failure))
        {
            Assert.True((await CreateService(context).LockUserAsync(_callerId, _targetId)).IsSuccess);
        }

        Assert.True(failure.Fired);
        await AssertLockedWithoutLiveSessionAsync(database);
        await AssertAnnouncedAsync(database, 1);
    }

    [PostgresFact]
    public async Task LockUser_CallerLosesUsersManageBeforeARetry_RetryIsRejectedAndNothingCommits()
    {
        await using var database = await SeedAsync();
        // The first attempt fails transiently after the caller's permission was revoked by another request
        var failure = new FailingCommandInterceptor("\"TwoFactorChallenges\"", transient: true, beforeThrow: async () =>
        {
            await using var other = database.CreateContext();
            await other.RoleClaims.Where(c => c.ClaimValue == AppPermissions.PlatformUsers.Manage).ExecuteDeleteAsync();
        });

        Result result;
        await using (var context = database.CreateContext(failure))
        {
            result = await CreateService(context).LockUserAsync(_callerId, _targetId);
        }

        Assert.True(failure.Fired);
        Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        await using var verify = database.CreateContext();
        Assert.Null((await verify.Users.SingleAsync(u => u.Id == _targetId)).LockoutEnd);
        Assert.False((await verify.RefreshTokens.SingleAsync()).IsInvalidated);
        await AssertNoSessionRecordRevokedAsync(database);
        await AssertAnnouncedAsync(database, 0);
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LockUser_AuthorityLostDuringTokenInvalidation_RollsBack(bool targetPromoted)
    {
        await using var database = await SeedAsync();
        await using (var setup = database.CreateContext())
        {
            await setup.Roles.Where(r => r.Id == database.UserRoleId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(r => r.Scope, RoleScope.Platform));
        }
        var hold = new HeldCommand("UPDATE auth.\"RefreshTokens\"");
        await using var context = database.CreateContext(hold);
        var locking = CreateService(context).LockUserAsync(_callerId, _targetId);
        try
        {
            await hold.Reached.WaitAsync(Timeout);
            await using var other = database.CreateContext();
            if (targetPromoted)
            {
                // Raise the target's existing role to the caller's rank without touching the locked user.
                Assert.Equal(1, await other.Roles.Where(r => r.Id == database.UserRoleId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(r => r.Rank, 200)));
            }
            else
            {
                Assert.Equal(1, await other.RoleClaims.Where(c => c.ClaimValue == AppPermissions.PlatformUsers.Manage)
                    .ExecuteDeleteAsync());
            }
        }
        finally
        {
            hold.Release();
            await SettleAsync(locking);
        }

        Assert.Equal(targetPromoted ? ErrorMessages.Admin.HierarchyInsufficient : ErrorMessages.Auth.InsufficientPermissions,
            (await locking).Error);
        await using var verify = database.CreateContext();
        var user = await verify.Users.SingleAsync(u => u.Id == _targetId);
        Assert.Null(user.LockoutEnd);
        Assert.Equal(OriginalStamp, user.SecurityStamp);
        Assert.False((await verify.RefreshTokens.SingleAsync()).IsInvalidated);
        Assert.False((await verify.TwoFactorChallenges.SingleAsync()).IsUsed);
        await AssertNoSessionRecordRevokedAsync(database);
        await AssertAnnouncedAsync(database, 0);
    }

    [PostgresFact]
    public async Task LockUser_SessionRecordRevocationFails_RollsEverythingBack()
    {
        await using var database = await SeedAsync();
        var failure = new FailingCommandInterceptor("auth.\"Sessions\"");

        await using (var context = database.CreateContext(failure))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CreateService(context).LockUserAsync(_callerId, _targetId));
        }

        Assert.True(failure.Fired);
        await using (var verify = database.CreateContext())
        {
            var stored = await verify.Users.SingleAsync(u => u.Id == _targetId);
            Assert.Null(stored.LockoutEnd);
            Assert.Equal(OriginalStamp, stored.SecurityStamp);
            Assert.False((await verify.RefreshTokens.SingleAsync()).IsInvalidated);
            Assert.False((await verify.TwoFactorChallenges.SingleAsync()).IsUsed);
        }

        await AssertNoSessionRecordRevokedAsync(database);
        await AssertAnnouncedAsync(database, 0);
    }

    [PostgresFact]
    public async Task LockUser_TransientSessionRecordFailure_RetriesAndCompletesOnce()
    {
        await using var database = await SeedAsync();
        var failure = new FailingCommandInterceptor("auth.\"Sessions\"", transient: true);

        await using (var context = database.CreateContext(failure))
        {
            Assert.True((await CreateService(context).LockUserAsync(_callerId, _targetId)).IsSuccess);
        }

        Assert.True(failure.Fired);
        await AssertLockedWithoutLiveSessionAsync(database);
        await AssertAnnouncedAsync(database, 1);
    }

    [PostgresFact]
    public Task LockUser_CommitSucceedsButReportsTransientFailure_CompletesOnce() =>
        AssertLockSurvivesCommitInterruptionAsync(lostAcknowledgement: true);

    [PostgresFact]
    public Task LockUser_RequestAbortedDuringCommit_CompletesOnce() =>
        AssertLockSurvivesCommitInterruptionAsync(lostAcknowledgement: false);

    private async Task AssertLockSurvivesCommitInterruptionAsync(bool lostAcknowledgement)
    {
        await using var database = await SeedAsync();
        using var interruption = new CommitInterruption(lostAcknowledgement);
        await using var context = database.CreateContext(interruption.Interceptors);
        interruption.Arm();

        var result = await CreateService(context).LockUserAsync(_callerId, _targetId, interruption.RequestToken);

        Assert.True(result.IsSuccess);
        interruption.AssertHappened();
        await AssertLockedWithoutLiveSessionAsync(database);
        await AssertAnnouncedAsync(database, 1);
    }

    [PostgresFact]
    public async Task LockUser_CommitAcknowledgementLostAfterTheCallerLostUsersManage_StillCompletesOnce()
    {
        await using var database = await SeedAsync();
        // The lock commits, the caller's permission is revoked, and only then is the commit reported as failed: the
        // retry must recognise its own commit instead of re-authorizing and reporting a failure for a saved lock
        var lostAcknowledgement = new FailFirstCommitAfterSuccessInterceptor(async () =>
        {
            await using var other = database.CreateContext();
            await other.RoleClaims.Where(c => c.ClaimValue == AppPermissions.PlatformUsers.Manage).ExecuteDeleteAsync();
        });

        Result result;
        await using (var context = database.CreateContext(lostAcknowledgement))
        {
            result = await CreateService(context).LockUserAsync(_callerId, _targetId);
        }

        Assert.True(lostAcknowledgement.Fired);
        Assert.True(result.IsSuccess);
        await AssertLockedWithoutLiveSessionAsync(database);
        await AssertAnnouncedAsync(database, 1);
    }

    [PostgresFact]
    public async Task LockUser_CommitOutcomeUnknown_EvictsCachesWithoutAnnouncingSuccess()
    {
        await using var database = await SeedAsync();
        var cache = Substitute.For<HybridCache>();
        var lost = new InvalidOperationException("commit outcome unavailable");
        var interruption = new FailFirstCommitAfterSuccessInterceptor(() => throw lost);
        await using var context = database.CreateContext(interruption);
        var admin = AdminLockFixture.Create(context, _clock, _templatedEmailSender, _logger, cache);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => admin.LockUserAsync(_callerId, _targetId));

        Assert.Same(lost, error);
        await AssertLockedWithoutLiveSessionAsync(database);
        await using var verify = database.CreateContext();
        Assert.Equal(AuditActions.AdminLockUser, (await verify.AuditEvents.SingleAsync()).Action);
        await cache.Received(1).RemoveAsync(CacheKeys.SecurityStamp(_targetId), CancellationToken.None);
        await cache.Received(1).RemoveAsync(CacheKeys.User(_targetId), CancellationToken.None);
        await _templatedEmailSender.DidNotReceive().SendSafeAsync(EmailTemplateNames.AdminLockAccount,
            Arg.Any<AdminLockAccountModel>(), TargetEmail, CancellationToken.None);
    }

    [PostgresFact]
    public async Task LockUser_UnlockAfterLostAcknowledgement_DoesNotLockAgain()
    {
        await using var database = await SeedAsync();
        var signInAfterUnlock = Guid.NewGuid();
        var interruption = new FailFirstCommitAfterSuccessInterceptor(async () =>
        {
            await using var other = database.CreateContext();
            await other.Set<AdministrativeLock>().Where(l => l.UserId == _targetId).ExecuteDeleteAsync();
            await other.Users.Where(u => u.Id == _targetId).ExecuteUpdateAsync(setters => setters
                .SetProperty(u => u.LockoutEnd, (DateTimeOffset?)null)
                .SetProperty(u => u.SecurityStamp, "after-unlock"));
            // The unlocked user signs in again before the retry: the retry must not revoke the new session
            other.Add(NewSession(_targetId, signInAfterUnlock));
            await other.SaveChangesAsync();
        });
        await using var context = database.CreateContext(interruption);

        var result = await CreateService(context).LockUserAsync(_callerId, _targetId);

        Assert.True(interruption.Fired);
        Assert.True(result.IsSuccess);
        await using var verify = database.CreateContext();
        var user = await verify.Users.SingleAsync(u => u.Id == _targetId);
        Assert.Null(user.LockoutEnd);
        Assert.Equal("after-unlock", user.SecurityStamp);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime,
            (await verify.Set<UserSession>().SingleAsync(s => s.Id == _targetSessionId)).RevokedAt);
        Assert.Null((await verify.Set<UserSession>().SingleAsync(s => s.Id == signInAfterUnlock)).RevokedAt);
        await AssertAnnouncedAsync(database, 1);
    }

    [PostgresFact]
    public async Task SignIn_TokenSavedWhileTheLockIsUncommitted_WaitsAndIsRejected()
    {
        await using var database = await SeedAsync();
        await using var signInContext = database.CreateContext();
        // The sign-in read the user (old stamp, not locked) before the lock started
        var signedIn = await signInContext.Users.SingleAsync(u => u.Id == _targetId);
        var hold = new HeldCommit();
        await using var lockContext = database.CreateContext(hold);
        Task<Result>? locking = null;
        Task<bool>? issue = null;
        try
        {
            locking = CreateService(lockContext).LockUserAsync(_callerId, _targetId);
            await hold.Reached.WaitAsync(Timeout);

            issue = signInContext.TrySaveIssuedAsync(signedIn, NewToken(_targetId), _clock.GetUtcNow());
            await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
            Assert.False(issue.IsCompleted);

            hold.Release();
            Assert.True((await locking.WaitAsync(Timeout)).IsSuccess);
            Assert.False(await issue.WaitAsync(Timeout));
        }
        finally
        {
            hold.Release();
            await SettleAsync(locking, issue);
        }

        await AssertLockedWithoutLiveSessionAsync(database);
    }

    [PostgresFact]
    public async Task Refresh_WhileTheLockIsUncommitted_WaitsAndFailsClosed()
    {
        await using var database = await SeedAsync();
        var hold = new HeldCommit();
        await using var lockContext = database.CreateContext(hold);
        await using var refreshContext = database.CreateContext();
        Task<Result>? locking = null;
        Task<Result<AuthenticationOutput>>? refresh = null;
        try
        {
            locking = CreateService(lockContext).LockUserAsync(_callerId, _targetId);
            await hold.Reached.WaitAsync(Timeout);

            refresh = CreateTokenSessionService(refreshContext)
                .RefreshTokenAsync(RefreshTokenValue, useCookies: false, CancellationToken.None);
            await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
            Assert.False(refresh.IsCompleted);

            hold.Release();
            Assert.True((await locking.WaitAsync(Timeout)).IsSuccess);
            Assert.Equal(ErrorMessages.Auth.TokenInvalidated, (await refresh.WaitAsync(Timeout)).Error);
        }
        finally
        {
            hold.Release();
            await SettleAsync(locking, refresh);
        }

        await AssertLockedWithoutLiveSessionAsync(database);
    }

    [PostgresFact]
    public async Task Lock_WhileARefreshIsUncommitted_WaitsAndRevokesItsSuccessor()
    {
        await using var database = await SeedAsync();
        var hold = new HeldCommit();
        await using var refreshContext = database.CreateContext(hold);
        await using var lockContext = database.CreateContext();
        Task<Result<AuthenticationOutput>>? refresh = null;
        Task<Result>? locking = null;
        try
        {
            refresh = CreateTokenSessionService(refreshContext)
                .RefreshTokenAsync(RefreshTokenValue, useCookies: false, CancellationToken.None);
            await hold.Reached.WaitAsync(Timeout);

            locking = CreateService(lockContext).LockUserAsync(_callerId, _targetId);
            await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
            Assert.False(locking.IsCompleted);

            hold.Release();
            Assert.True((await refresh.WaitAsync(Timeout)).IsSuccess);
            Assert.True((await locking.WaitAsync(Timeout)).IsSuccess);
        }
        finally
        {
            hold.Release();
            await SettleAsync(refresh, locking);
        }

        await using var verify = database.CreateContext();
        Assert.Equal(2, await verify.RefreshTokens.CountAsync());
        await AssertLockedWithoutLiveSessionAsync(database);
    }

    [PostgresFact]
    public async Task Refresh_ClaimingWhileTheLockHoldsOnlyTheUserRow_LeavesNoLiveSession()
    {
        await using var database = await SeedAsync();
        // The lock holds the user row but has not updated the tokens yet, while the refresh claims its parent and
        // then waits for the user row to insert the successor. The lock's update of the parent then waits for the
        // refresh: PostgreSQL breaks that cycle by aborting one side, which retries and fails closed.
        var hold = new HeldCommand("UPDATE auth.\"RefreshTokens\"");
        await using var lockContext = database.CreateContext(hold);
        await using var refreshContext = database.CreateContext();
        Task<Result>? locking = null;
        Task<Result<AuthenticationOutput>>? refresh = null;
        try
        {
            locking = CreateService(lockContext).LockUserAsync(_callerId, _targetId);
            await hold.Reached.WaitAsync(Timeout);

            refresh = CreateTokenSessionService(refreshContext)
                .RefreshTokenAsync(RefreshTokenValue, useCookies: false, CancellationToken.None);
            await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);

            hold.Release();
            Assert.True((await locking.WaitAsync(Timeout)).IsSuccess);
            var refreshed = await refresh.WaitAsync(Timeout);
            Assert.True(refreshed.IsSuccess || refreshed.Error == ErrorMessages.Auth.TokenInvalidated);
        }
        finally
        {
            hold.Release();
            await SettleAsync(locking, refresh);
        }

        await AssertLockedWithoutLiveSessionAsync(database);
        await AssertAnnouncedAsync(database, 1);
    }

    [PostgresFact]
    public async Task Lock_ContainsOnlyAffectedOwnerships_UnlockDoesNotRestoreThem()
    {
        await using var database = await SeedAsync();
        await using var db = database.CreateContext();
        var sole = Guid.NewGuid();
        var shared = Guid.NewGuid();
        var unrelated = Guid.NewGuid();
        db.Add(new WorkspaceInstallation { DefaultWorkspaceId = sole, Multiple = true });
        foreach (var id in new[] { sole, shared, unrelated })
        {
            db.AddRange(
                new Workspace { Id = id, Name = "Example", Status = WorkspaceStatus.Active },
                new WorkspaceMembership { TenantId = id, Id = Guid.NewGuid(), UserId = _callerId, IsOwner = id != sole },
                new WorkspaceMembership { TenantId = id, Id = Guid.NewGuid(), UserId = _targetId, IsOwner = id != unrelated });
        }

        await db.SaveChangesAsync();
        await using var reader = database.CreateContext();
        Task<WorkspaceAuthority?> ReadAsync(Guid account, Guid id) =>
            reader.ReadWorkspaceAuthorityAsync(account, TenantScope.ForTenant(id));

        Assert.NotNull(await ReadAsync(_callerId, sole));
        Assert.NotNull(await ReadAsync(_targetId, shared));
        var service = CreateService(db);
        Assert.True((await service.LockUserAsync(_callerId, _targetId)).IsSuccess);
        Assert.Null(await ReadAsync(_callerId, sole));
        Assert.Null(await ReadAsync(_targetId, unrelated));
        Assert.NotNull(await ReadAsync(_callerId, shared));
        Assert.True((await service.UnlockUserAsync(_callerId, _targetId)).IsSuccess);
        Assert.Null(await ReadAsync(_callerId, sole));
        Assert.Null(await ReadAsync(_targetId, shared));
        Assert.NotNull(await ReadAsync(_callerId, shared));
        Assert.NotNull(await ReadAsync(_targetId, unrelated));

        // Simulate fresh acceptance for only the shared workspace. A subsequent lock voids it.
        var receipt = await reader.Set<OwnershipRevocation>().Select(r => r.LockId).SingleAsync();
        await db.Set<WorkspaceMembership>().Where(m => m.TenantId == shared && m.UserId == _targetId)
            .ExecuteUpdateAsync(set => set.SetProperty(m => m.OwnerApprovedAfterLockId, receipt));
        Assert.NotNull(await ReadAsync(_targetId, shared));
        Assert.Null(await ReadAsync(_targetId, sole));
        Assert.True((await service.LockUserAsync(_callerId, _targetId)).IsSuccess);
        Assert.True((await service.UnlockUserAsync(_callerId, _targetId)).IsSuccess);
        Assert.Null(await ReadAsync(_targetId, shared));
        Assert.NotEqual(receipt, await reader.Set<OwnershipRevocation>().Select(r => r.LockId).SingleAsync());
    }

    [PostgresFact]
    public async Task CompetingOwnerLocks_BothCommitAndFreezeWithoutChangingWorkspaceState()
    {
        await using var database = await SeedAsync();
        var second = Guid.NewGuid();
        var id = Guid.NewGuid();
        var scope = TenantScope.ForTenant(id);
        await using var reader = database.CreateContext();
        reader.AddRange(CreateStoredUser(second, "second@example.com"),
            new WorkspaceInstallation { DefaultWorkspaceId = id, Multiple = false },
            new IdentityUserRole<Guid> { UserId = second, RoleId = database.UserRoleId },
            new Workspace { Id = id, Name = "Example", Status = WorkspaceStatus.Active },
            new WorkspaceMembership { TenantId = id, Id = Guid.NewGuid(), UserId = _targetId, IsOwner = true },
            new WorkspaceMembership { TenantId = id, Id = Guid.NewGuid(), UserId = second, IsOwner = true },
            new WorkspaceMembership { TenantId = id, Id = Guid.NewGuid(), UserId = _callerId });
        await reader.SaveChangesAsync();
        var hold = new HeldCommit();
        await using var firstDb = database.CreateContext(hold);
        await using var secondDb = database.CreateContext();
        var firstLock = CreateService(firstDb).LockUserAsync(_callerId, _targetId);
        Task<Result>? secondLock = null;
        try
        {
            await hold.Reached.WaitAsync(Timeout);
            secondLock = CreateService(secondDb).LockUserAsync(_callerId, second);
            await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
            Assert.NotNull(await reader.ReadWorkspaceAuthorityAsync(_callerId, scope));
            hold.Release();
            Assert.True((await firstLock.WaitAsync(Timeout)).IsSuccess);
            Assert.True((await secondLock.WaitAsync(Timeout)).IsSuccess);
        }
        finally
        {
            hold.Release();
            await SettleAsync(firstLock, secondLock);
        }

        Assert.Null(await reader.ReadWorkspaceAuthorityAsync(_callerId, scope));
        Assert.Equal(2, await reader.Set<OwnershipRevocation>().CountAsync());
        Assert.Equal(WorkspaceStatus.Active, await reader.Set<Workspace>().Select(w => w.Status).SingleAsync());
        Assert.True((await CreateService(firstDb).UnlockUserAsync(_callerId, _targetId)).IsSuccess);
        Assert.Null(await reader.ReadWorkspaceAuthorityAsync(_callerId, scope));
    }

    [PostgresFact]
    public async Task Lock_AfterAFailedAttemptsLockout_ReplacesItAndRevokesSessions()
    {
        await using var database = await SeedAsync();
        await using (var seed = database.CreateContext())
        {
            // The automatic lockout after failed sign-ins keeps existing sessions; an admin lock still ends them
            await seed.Users.Where(u => u.Id == _targetId).ExecuteUpdateAsync(s => s
                .SetProperty(u => u.LockoutEnd, _clock.GetUtcNow().AddMinutes(5))
                .SetProperty(u => u.AccessFailedCount, 5));
        }

        await using (var context = database.CreateContext())
        {
            Assert.True((await CreateService(context).LockUserAsync(_callerId, _targetId)).IsSuccess);
        }

        await AssertLockedWithoutLiveSessionAsync(database);
        await using var verify = database.CreateContext();
        Assert.Equal(5, (await verify.Users.SingleAsync(u => u.Id == _targetId)).AccessFailedCount);
    }

    /// <summary>
    /// Stores an Admin caller holding <c>users.manage</c> and a lockable target with the User role, one live refresh
    /// token with its session record and one open two-factor challenge. The caller has a session record too.
    /// </summary>
    private async Task<IdentityPostgresDatabase> SeedAsync()
    {
        var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        context.Users.AddRange(CreateStoredUser(_callerId, "caller@example.com"),
            CreateStoredUser(_targetId, TargetEmail));
        context.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _targetId, RoleId = database.UserRoleId });
        context.RefreshTokens.Add(NewToken(_targetId, HashHelper.Sha256(RefreshTokenValue), _targetSessionId));
        context.AddRange(NewSession(_targetId, _targetSessionId), NewSession(_callerId, _callerSessionId));
        var utcNow = _clock.GetUtcNow().UtcDateTime;
        context.TwoFactorChallenges.Add(new TwoFactorChallenge
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256("challenge"),
            UserId = _targetId,
            CreatedAt = utcNow,
            ExpiresAt = utcNow.AddMinutes(5)
        });
        await context.SaveChangesAsync();
        TestRoles.SeedPlatformAssigned(context, _callerId, AppRoles.Admin, AppPermissions.PlatformUsers.Manage);
        return database;
    }

    private static ApplicationUser CreateStoredUser(Guid id, string email) => new()
    {
        Id = id,
        UserName = email,
        NormalizedUserName = email.ToUpperInvariant(),
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        EmailConfirmed = true,
        LockoutEnabled = true,
        SecurityStamp = OriginalStamp
    };

    private RefreshToken NewToken(Guid userId, string? hash = null, Guid? sessionId = null) => new()
    {
        Id = Guid.NewGuid(),
        Token = hash ?? HashHelper.Sha256(Guid.NewGuid().ToString()),
        UserId = userId,
        CreatedAt = _clock.GetUtcNow().UtcDateTime,
        ExpiredAt = _clock.GetUtcNow().UtcDateTime.AddDays(7),
        SessionId = sessionId ?? Guid.NewGuid()
    };

    private UserSession NewSession(Guid userId, Guid sessionId) => new()
    {
        Id = sessionId,
        UserId = userId,
        CreatedAt = _clock.GetUtcNow().UtcDateTime,
        ExpiresAt = _clock.GetUtcNow().UtcDateTime.AddDays(7),
        IsPersistent = false
    };

    private AdminService CreateService(MyProjectDbContext context) =>
        AdminLockFixture.Create(context, _clock, _templatedEmailSender, _logger);

    private TokenSessionService CreateTokenSessionService(MyProjectDbContext context)
    {
        var tokenProvider = Substitute.For<ITokenProvider>();
        tokenProvider.GenerateAccessToken(Arg.Any<ApplicationUser>(), Arg.Any<Guid>(), Arg.Any<AccessTokenWindow>()).Returns("access-token");
        tokenProvider.GenerateRefreshToken().Returns(_ => Guid.NewGuid().ToString());
        return new TokenSessionService(tokenProvider, _clock, Substitute.For<ICookieService>(),
            Substitute.For<HybridCache>(), AdminLockFixture.CreateAuthOptions(), context, NullLogger<TokenSessionService>.Instance,
            new AuthenticationMetrics(_meterFactory));
    }

    /// <summary>
    /// Waits for both requests after the test released what it held, so a failed assertion never disposes a context while its
    /// request still holds a transaction open (which would leave the test database impossible to drop).
    /// </summary>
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

    private async Task AssertLockedWithoutLiveSessionAsync(IdentityPostgresDatabase database)
    {
        await using var verify = database.CreateContext();
        var stored = await verify.Users.SingleAsync(u => u.Id == _targetId);
        var incident = await verify.Set<AdministrativeLock>().SingleAsync();
        Assert.Equal(_targetId, incident.UserId);
        Assert.Equal(incident.LockId, (await verify.Set<OwnershipRevocation>().SingleAsync(r => r.UserId == _targetId)).LockId);
        Assert.True(await verify.AuditEvents.AnyAsync(e => e.Id == incident.LockId && e.Action == AuditActions.AdminLockUser));
        Assert.Equal(_clock.GetUtcNow().AddYears(100), stored.LockoutEnd);
        Assert.NotEqual(OriginalStamp, stored.SecurityStamp);
        Assert.Empty(await verify.RefreshTokens.Where(t => !t.IsInvalidated).ToListAsync());
        Assert.Empty(await verify.TwoFactorChallenges.Where(c => !c.IsUsed).ToListAsync());
        // Every session record of the target is revoked at the lock's time, and the caller's is untouched
        var targetSessions = await verify.Set<UserSession>().Where(s => s.UserId == _targetId).ToListAsync();
        Assert.Contains(targetSessions, s => s.Id == _targetSessionId);
        Assert.All(targetSessions, s => Assert.Equal(_clock.GetUtcNow().UtcDateTime, s.RevokedAt));
        Assert.Null((await verify.Set<UserSession>().SingleAsync(s => s.Id == _callerSessionId)).RevokedAt);
    }

    private static async Task AssertNoSessionRecordRevokedAsync(IdentityPostgresDatabase database)
    {
        await using var verify = database.CreateContext();
        Assert.Equal(2, await verify.Set<UserSession>().CountAsync());
        Assert.Empty(await verify.Set<UserSession>().Where(s => s.RevokedAt != null).ToListAsync());
    }

    private async Task AssertAnnouncedAsync(IdentityPostgresDatabase database, int count)
    {
        await using var verify = database.CreateContext();
        Assert.Equal(count, await verify.AuditEvents.CountAsync(e => e.Action == AuditActions.AdminLockUser
            && e.UserId == _callerId && e.TargetEntityType == AuditTargetTypes.User && e.TargetEntityId == _targetId));
        await _templatedEmailSender.Received(count).SendSafeAsync(EmailTemplateNames.AdminLockAccount,
            Arg.Any<AdminLockAccountModel>(), TargetEmail, CancellationToken.None);
    }

    /// <summary>
    /// Fails the first command whose text contains <paramref name="tableName"/>, before it runs: with a non-transient
    /// exception, or with one the retrying execution strategy retries.
    /// </summary>
    private sealed class FailingCommandInterceptor(string tableName, bool transient = false,
        Func<Task>? beforeThrow = null) : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Fired && command.CommandText.Contains(tableName, StringComparison.Ordinal))
            {
                Fired = true;
                if (beforeThrow is not null)
                {
                    await beforeThrow();
                }

                throw transient
                    ? FailFirstCommitAfterSuccessInterceptor.CreateTransientException()
                    : new InvalidOperationException("simulated revocation failure");
            }

            return result;
        }
    }
}
