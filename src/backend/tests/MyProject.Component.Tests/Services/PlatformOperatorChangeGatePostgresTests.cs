using System.Data.Common;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Cookies;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Avatar;
using MyProject.Application.Features.Email;
using MyProject.Application.Features.FileStorage;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Identity.Dtos;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Admin.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Configurations;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;
using Npgsql;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// The platform operator gate against a real PostgreSQL database: account deletion, operator role removal and
/// administrative lock each take it first, so a lock decides on the outcome of an in-flight deletion or demotion,
/// and a SERIALIZABLE demotion that waited still reads what the previous holder committed. The operator role sits
/// at rank 0, below the Admin caller, so only the operator guard can refuse. Every lock wait of a guarded transaction
/// is bounded, and a wait that runs out fails once with a conflict instead of spending the retry budget.
/// </summary>
public sealed class PlatformOperatorChangeGatePostgresTests
{
    private const string OriginalStamp = "original-stamp";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly Guid _callerId = Guid.NewGuid();
    private readonly Guid _lockTargetId = Guid.NewGuid();
    private readonly Guid _otherOperatorId = Guid.NewGuid();
    private readonly CapturingLogger<AdminService> _logger = new();
    private Guid _operatorRoleId;

    [PostgresFact]
    public async Task LockUser_SoleOperatorWithALoweredRank_IsRefusedAndKeepsSessions()
    {
        await using var database = await SeedAsync(withOtherOperator: false);

        Result result;
        await using (var context = database.CreateContext())
        {
            result = await CreateService(context).LockUserAsync(_callerId, _lockTargetId);
        }

        Assert.Equal(ErrorMessages.Admin.LastPlatformOperatorCannotLock, result.Error);
        await AssertLockTargetUntouchedAsync(database);
    }

    [PostgresFact]
    public async Task LockUser_WhileTheOtherOperatorsRoleRemovalIsUncommitted_WaitsAndIsRefused()
    {
        await using var database = await SeedAsync(withOtherOperator: true);
        var hold = new HeldCommit();
        await using var removalContext = database.CreateContext(hold);
        await using var lockContext = database.CreateContext();
        Task<Result>? removal = null;
        Task<Result>? locking = null;
        try
        {
            removal = CreateService(removalContext, await RoleManagerForAsync(removalContext))
                .RemoveRoleByIdAsync(_callerId, _otherOperatorId, _operatorRoleId);
            await hold.Reached.WaitAsync(Timeout);

            locking = CreateService(lockContext).LockUserAsync(_callerId, _lockTargetId);
            await WaitForGateWaitersAsync(database, waiting: true);
            Assert.False(locking.IsCompleted);

            hold.Release();
            Assert.True((await removal.WaitAsync(Timeout)).IsSuccess);
            Assert.Equal(ErrorMessages.Admin.LastPlatformOperatorCannotLock, (await locking.WaitAsync(Timeout)).Error);
        }
        finally
        {
            hold.Release();
            await SettleAsync(removal, locking);
        }

        await AssertLockTargetUntouchedAsync(database);
    }

    [PostgresFact]
    public async Task LockUser_WhileTheOtherOperatorsDeletionIsUncommitted_WaitsAndIsRefused()
    {
        await using var database = await SeedAsync(withOtherOperator: true);
        var hold = new HeldCommit();
        await using var deletionContext = database.CreateContext(hold);
        await using var lockContext = database.CreateContext();
        Task<Result>? deletion = null;
        Task<Result>? locking = null;
        try
        {
            deletion = CreateService(deletionContext).DeleteUserAsync(_callerId, _otherOperatorId);
            await hold.Reached.WaitAsync(Timeout);

            locking = CreateService(lockContext).LockUserAsync(_callerId, _lockTargetId);
            await WaitForGateWaitersAsync(database, waiting: true);
            Assert.False(locking.IsCompleted);

            hold.Release();
            Assert.True((await deletion.WaitAsync(Timeout)).IsSuccess);
            Assert.Equal(ErrorMessages.Admin.LastPlatformOperatorCannotLock, (await locking.WaitAsync(Timeout)).Error);
        }
        finally
        {
            hold.Release();
            await SettleAsync(deletion, locking);
        }

        await AssertLockTargetUntouchedAsync(database);
        await using var verify = database.CreateContext();
        Assert.False(await verify.Users.AnyAsync(u => u.Id == _otherOperatorId));
    }

    [PostgresFact]
    public async Task RemoveRole_AfterWaitingOnAnUncommittedDemotion_ReadsItAndIsRefused()
    {
        await using var database = await SeedAsync(withOtherOperator: true);
        Task<Result>? removal = null;
        await using var removalContext = database.CreateContext();

        // A plain READ COMMITTED transaction holds the gate and demotes the lock target. PostgreSQL's serializable
        // conflict detection does not see it, so only a snapshot taken after the wait can catch the demotion.
        await using (var holder = await GateHolder.TakeAsync(database))
        {
            await holder.ExecuteAsync("""DELETE FROM auth."UserRoles" WHERE "UserId" = @user AND "RoleId" = @role""",
                ("user", _lockTargetId), ("role", _operatorRoleId));

            removal = CreateService(removalContext, await RoleManagerForAsync(removalContext))
                .RemoveRoleByIdAsync(_callerId, _otherOperatorId, _operatorRoleId);
            await WaitForGateWaitersAsync(database, waiting: true);
            Assert.False(removal.IsCompleted);

            await holder.CommitAsync();
        }

        Assert.Equal(ErrorMessages.Admin.LastRoleHolder, (await removal.WaitAsync(Timeout)).Error);
        await using var verify = database.CreateContext();
        Assert.True(await verify.UserRoles.AnyAsync(ur => ur.UserId == _otherOperatorId && ur.RoleId == _operatorRoleId));
    }

    [PostgresTheory]
    [InlineData("demote")]
    [InlineData("delete")]
    [InlineData("lock")]
    public async Task LastOperatorChange_WhileTheOtherOperatorIsBeingLocked_WaitsAndIsRefused(string operation)
    {
        await using var database = await SeedAsync(withOtherOperator: true);
        var hold = new HeldCommit();
        await using var lockContext = database.CreateContext(hold);
        await using var removalContext = database.CreateContext();
        Task<Result>? locking = null;
        Task<Result>? removal = null;
        try
        {
            locking = CreateService(lockContext).LockUserAsync(_callerId, _lockTargetId);
            await hold.Reached.WaitAsync(Timeout);

            var service = CreateService(removalContext, await RoleManagerForAsync(removalContext));
            var (attempt, expected) = operation switch
            {
                "demote" => (service.RemoveRoleByIdAsync(_callerId, _otherOperatorId, _operatorRoleId),
                    ErrorMessages.Admin.LastRoleHolder),
                "delete" => (service.DeleteUserAsync(_callerId, _otherOperatorId),
                    ErrorMessages.Admin.LastPlatformOperatorCannotDelete),
                "lock" => (service.LockUserAsync(_callerId, _otherOperatorId),
                    ErrorMessages.Admin.LastPlatformOperatorCannotLock),
                _ => throw new ArgumentOutOfRangeException(nameof(operation))
            };
            removal = attempt;
            await WaitForGateWaitersAsync(database, waiting: true);
            Assert.False(removal.IsCompleted);

            hold.Release();
            Assert.True((await locking.WaitAsync(Timeout)).IsSuccess);
            Assert.Equal(expected, (await removal.WaitAsync(Timeout)).Error);
        }
        finally
        {
            hold.Release();
            await SettleAsync(locking, removal);
        }

        await using var verify = database.CreateContext();
        Assert.NotNull((await verify.Users.SingleAsync(u => u.Id == _lockTargetId)).LockoutEnd);
        Assert.Equal(_lockTargetId, (await verify.Set<AdministrativeLock>().SingleAsync()).UserId);
        Assert.Null((await verify.Users.SingleAsync(u => u.Id == _otherOperatorId)).LockoutEnd);
        Assert.True(await verify.UserRoles.AnyAsync(ur => ur.UserId == _otherOperatorId && ur.RoleId == _operatorRoleId));
    }

    [PostgresTheory]
    [InlineData("delete")]
    [InlineData("self-delete")]
    [InlineData("demote")]
    [InlineData("lock")]
    [InlineData("unlock")]
    public async Task OperatorChange_WhileAnotherTransactionHoldsTheGate_GivesUpOnceWithAConflict(string operation)
    {
        await using var database = await SeedAsync(withOtherOperator: true);
        var attempts = new TransactionCounter();
        await using var context = database.CreateContext(attempts);
        var service = CreateService(context, await RoleManagerForAsync(context));

        Result result;
        await using (var holder = await GateHolder.TakeAsync(database))
        {
            var change = operation switch
            {
                "delete" => service.DeleteUserAsync(_callerId, _otherOperatorId),
                "self-delete" => CreateUserService(context, _otherOperatorId)
                    .DeleteAccountAsync(new DeleteAccountInput("any-password")),
                "demote" => service.RemoveRoleByIdAsync(_callerId, _otherOperatorId, _operatorRoleId),
                "lock" => service.LockUserAsync(_callerId, _lockTargetId),
                "unlock" => service.UnlockUserAsync(_callerId, _lockTargetId),
                _ => throw new ArgumentOutOfRangeException(nameof(operation))
            };
            await WaitForGateWaitersAsync(database, waiting: true);
            result = await change.WaitAsync(Timeout);
        }

        Assert.Equal(operation == "self-delete" ? ErrorMessages.User.DeleteBusy : ErrorMessages.Admin.AccountChangeBusy,
            result.Error);
        Assert.Equal(ErrorType.Conflict, result.ErrorType);
        Assert.Equal(1, attempts.Started);
        await AssertLockTargetUntouchedAsync(database);
        await AssertOtherOperatorUntouchedAsync(database);
    }

    [PostgresFact]
    public async Task RemoveRole_WhileACompetingLockIsUncommitted_GivesUpAndCanBeRepeated()
    {
        await using var database = await SeedAsync(withOtherOperator: true);
        var hold = new HeldCommit();
        var attempts = new TransactionCounter();
        await using var lockContext = database.CreateContext(hold);
        await using var removalContext = database.CreateContext(attempts);
        var removalService = CreateService(removalContext, await RoleManagerForAsync(removalContext));
        Task<Result>? locking = null;
        Result busy;
        try
        {
            locking = CreateService(lockContext).LockUserAsync(_callerId, _lockTargetId);
            await hold.Reached.WaitAsync(Timeout);

            busy = await removalService.RemoveRoleByIdAsync(_callerId, _otherOperatorId, _operatorRoleId)
                .WaitAsync(Timeout);
            Assert.False(locking.IsCompleted);

            hold.Release();
            Assert.True((await locking.WaitAsync(Timeout)).IsSuccess);
        }
        finally
        {
            hold.Release();
            await SettleAsync(locking);
        }

        Assert.Equal(ErrorMessages.Admin.AccountChangeBusy, busy.Error);
        Assert.Equal(ErrorType.Conflict, busy.ErrorType);
        Assert.Equal(1, attempts.Started);

        // Repeating the request decides on the committed lock
        var repeated = await removalService.RemoveRoleByIdAsync(_callerId, _otherOperatorId, _operatorRoleId);
        Assert.Equal(ErrorMessages.Admin.LastRoleHolder, repeated.Error);
        await AssertOtherOperatorUntouchedAsync(database);
    }

    [PostgresTheory]
    [InlineData("delete")]
    [InlineData("lock")]
    public async Task OperatorChange_WhileTheTargetRowIsLocked_GivesUpAndReleasesTheGate(string operation)
    {
        await using var database = await SeedAsync(withOtherOperator: true);
        var attempts = new TransactionCounter();
        await using var context = database.CreateContext(attempts);
        var service = CreateService(context);

        Result result;
        await using (await UncommittedWrite.HoldAsync(database,
            """UPDATE auth."Users" SET "AccessFailedCount" = 1 WHERE "Id" = @id""", ("id", _lockTargetId)))
        {
            // Deletion meets the row lock in SaveChanges (wrapped in DbUpdateException), lock in its FOR UPDATE read
            var change = operation switch
            {
                "delete" => service.DeleteUserAsync(_callerId, _lockTargetId),
                "lock" => service.LockUserAsync(_callerId, _lockTargetId),
                _ => throw new ArgumentOutOfRangeException(nameof(operation))
            };
            await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
            result = await change.WaitAsync(Timeout);

            // The row is still held, yet the gate is free for the next operator change
            await using (await GateHolder.TakeAsync(database).WaitAsync(Timeout))
            {
            }
        }

        Assert.Equal(ErrorMessages.Admin.AccountChangeBusy, result.Error);
        Assert.Equal(ErrorType.Conflict, result.ErrorType);
        Assert.Equal(1, attempts.Started);
        await AssertLockTargetUntouchedAsync(database);
    }

    [PostgresFact]
    public async Task LockUser_VerificationAfterALostCommitTimesOut_RetriesUntilItReadsTheReceipt()
    {
        await using var database = await SeedAsync(withOtherOperator: true);
        var attempts = new TransactionCounter();
        Task? releaseAfterTimeout = null;
        var lostAcknowledgement = new FailFirstCommitAfterSuccessInterceptor(async () =>
        {
            // Hold the gate across the first verification, and free it only once that wait has run out
            var holder = await GateHolder.TakeAsync(database);
            releaseAfterTimeout = Task.Run(async () =>
            {
                await using (holder)
                {
                    await WaitForGateWaitersAsync(database, waiting: true);
                    await WaitForGateWaitersAsync(database, waiting: false);
                }
            });
        });

        Result result;
        await using (var context = database.CreateContext(lostAcknowledgement, attempts))
        {
            result = await CreateService(context).LockUserAsync(_callerId, _lockTargetId).WaitAsync(Timeout);
        }

        Assert.True(lostAcknowledgement.Fired);
        Assert.NotNull(releaseAfterTimeout);
        await releaseAfterTimeout.WaitAsync(Timeout);
        Assert.True(result.IsSuccess);
        Assert.True(attempts.Started >= 3, $"Expected a timed-out verification and a retry, saw {attempts.Started} attempts.");
        await using var verify = database.CreateContext();
        Assert.Equal(_lockTargetId, (await verify.Set<AdministrativeLock>().SingleAsync()).UserId);
        Assert.Equal(AuditActions.AdminLockUser, (await verify.AuditEvents.SingleAsync()).Action);
    }

    [PostgresFact]
    public async Task DeleteUser_VerificationAfterALostCommitTimesOut_RetriesUntilItReadsTheReceipt()
    {
        await using var database = await SeedAsync(withOtherOperator: true);
        var attempts = new TransactionCounter();
        Task? releaseAfterTimeout = null;
        var lostAcknowledgement = new FailFirstCommitAfterSuccessInterceptor(async () =>
        {
            var holder = await GateHolder.TakeAsync(database);
            releaseAfterTimeout = Task.Run(async () =>
            {
                await using (holder)
                {
                    await WaitForGateWaitersAsync(database, waiting: true);
                    await WaitForGateWaitersAsync(database, waiting: false);
                }
            });
        });

        Result result;
        await using (var context = database.CreateContext(lostAcknowledgement, attempts))
        {
            result = await CreateService(context).DeleteUserAsync(_callerId, _otherOperatorId).WaitAsync(Timeout);
        }

        Assert.True(lostAcknowledgement.Fired);
        Assert.NotNull(releaseAfterTimeout);
        await releaseAfterTimeout.WaitAsync(Timeout);
        Assert.True(result.IsSuccess);
        Assert.True(attempts.Started >= 3, $"Expected a timed-out verification and a retry, saw {attempts.Started} attempts.");
        await using var verify = database.CreateContext();
        Assert.False(await verify.Users.AnyAsync(u => u.Id == _otherOperatorId));
        Assert.Equal(AuditActions.AdminDeleteUser, (await verify.AuditEvents.SingleAsync()).Action);
    }

    [PostgresFact]
    public async Task SerializeOperatorChanges_OutsideATransaction_Throws()
    {
        await using var database = await SeedAsync(withOtherOperator: false);
        await using var context = database.CreateContext();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new PlatformOperatorGuard(context).SerializeOperatorChangesAsync(CancellationToken.None));
    }

    /// <summary>
    /// Stores an Admin caller holding <c>users.manage</c>, a lockable target holding the rank-0 operator role with a
    /// live refresh token, and optionally a second eligible holder of that role.
    /// </summary>
    private async Task<IdentityPostgresDatabase> SeedAsync(bool withOtherOperator)
    {
        var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        context.Users.AddRange(CreateStoredUser(_callerId), CreateStoredUser(_lockTargetId));
        _operatorRoleId = TestRoles.AddOperatorRole(context, _lockTargetId);
        if (withOtherOperator)
        {
            context.Users.Add(CreateStoredUser(_otherOperatorId));
            context.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _otherOperatorId, RoleId = _operatorRoleId });
        }

        context.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            Token = Guid.NewGuid().ToString("N"),
            UserId = _lockTargetId,
            CreatedAt = _clock.GetUtcNow().UtcDateTime,
            ExpiredAt = _clock.GetUtcNow().UtcDateTime.AddDays(7),
            SessionId = Guid.NewGuid()
        });
        await context.SaveChangesAsync();
        TestRoles.SeedPlatformAssigned(context, _callerId, AppRoles.Admin, AppPermissions.PlatformUsers.Manage,
            AppPermissions.PlatformUsers.AssignRoles);
        return database;
    }

    private static ApplicationUser CreateStoredUser(Guid id)
    {
        var email = $"{id:N}@example.test";
        return new ApplicationUser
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
    }

    private AdminService CreateService(MyProjectDbContext context, RoleManager<ApplicationRole>? roleManager = null) =>
        AdminLockFixture.Create(context, _clock, Substitute.For<ITemplatedEmailSender>(), _logger,
            roleManager: roleManager);

    private static UserService CreateUserService(MyProjectDbContext context, Guid callerId)
    {
        var caller = Substitute.For<IUserContext>();
        caller.UserId.Returns(callerId);
        return new UserService(new ScriptedUserManager(context), caller, Substitute.For<HybridCache>(), context,
            Substitute.For<ICookieService>(), Substitute.For<IAuditService>(), Substitute.For<IFileStorageService>(),
            Substitute.For<IImageProcessingService>(), new RoleAuthorityResolver(context),
            new PlatformOperatorGuard(context), TimeProvider.System, Substitute.For<ILogger<UserService>>());
    }

    /// <summary>Resolves the operator role by id from the given context, as the real role manager would.</summary>
    private async Task<RoleManager<ApplicationRole>> RoleManagerForAsync(MyProjectDbContext context)
    {
        var role = await context.Roles.AsNoTracking().SingleAsync(r => r.Id == _operatorRoleId);
        var roleManager = IdentityMockHelpers.CreateMockRoleManager();
        roleManager.FindByIdAsync(_operatorRoleId.ToString()).Returns(role);
        return roleManager;
    }

    private async Task AssertLockTargetUntouchedAsync(IdentityPostgresDatabase database)
    {
        await using var verify = database.CreateContext();
        var stored = await verify.Users.SingleAsync(u => u.Id == _lockTargetId);
        Assert.Null(stored.LockoutEnd);
        Assert.Equal(OriginalStamp, stored.SecurityStamp);
        Assert.False((await verify.RefreshTokens.SingleAsync(t => t.UserId == _lockTargetId)).IsInvalidated);
        Assert.False(await verify.AuditEvents.AnyAsync(e => e.Action == AuditActions.AdminLockUser));
    }

    private async Task AssertOtherOperatorUntouchedAsync(IdentityPostgresDatabase database)
    {
        await using var verify = database.CreateContext();
        var stored = await verify.Users.SingleAsync(u => u.Id == _otherOperatorId);
        Assert.Null(stored.LockoutEnd);
        Assert.True(await verify.UserRoles.AnyAsync(ur => ur.UserId == _otherOperatorId && ur.RoleId == _operatorRoleId));
        Assert.False(await verify.AuditEvents.AnyAsync(e => e.TargetEntityId == _otherOperatorId));
    }

    /// <summary>
    /// Waits until some session waits on the platform operator gate itself, or until none does. Any other lock wait,
    /// such as one on a user row, does not count.
    /// </summary>
    private static async Task WaitForGateWaitersAsync(IdentityPostgresDatabase database, bool waiting)
    {
        await using var probe = database.CreateContext();
        var gate = AdministrativeLockConfiguration.QualifiedTableName;
        for (var attempt = 0; attempt < 400; attempt++)
        {
            var waiters = await probe.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM pg_locks
                WHERE locktype = 'relation' AND NOT granted AND relation = to_regclass({gate})
                """).SingleAsync();
            if (waiters > 0 == waiting)
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Fail(waiting ? "No session waited on the operator gate." : "A session kept waiting on the operator gate.");
    }

    /// <summary>
    /// Waits for every request after the test released what it held, so a failed assertion never disposes a context
    /// while its request still holds a transaction open.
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

    /// <summary>Counts transactions started on a context, one per attempt of the execution strategy.</summary>
    private sealed class TransactionCounter : DbTransactionInterceptor
    {
        private int _started;

        public int Started => Volatile.Read(ref _started);

        public override ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection,
            TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _started);
            return base.TransactionStartedAsync(connection, eventData, result, cancellationToken);
        }
    }

    /// <summary>A raw READ COMMITTED transaction that holds the platform operator gate until it ends.</summary>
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
                    "LOCK TABLE " + AdministrativeLockConfiguration.QualifiedTableName + " IN EXCLUSIVE MODE");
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
