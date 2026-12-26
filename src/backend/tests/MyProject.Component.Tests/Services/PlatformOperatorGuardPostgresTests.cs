using System.Data;
using Microsoft.EntityFrameworkCore;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;
using Npgsql;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Runs <see cref="PlatformOperatorGuard"/> against PostgreSQL: the eligibility join translates to
/// SQL, and concurrent deletions or role removals cannot leave only a pending operator.
/// </summary>
public class PlatformOperatorGuardPostgresTests
{
    private static readonly Error DeletionError = ErrorMessages.Admin.LastPlatformOperatorCannotDelete;
    private static readonly Error RemovalError = ErrorMessages.Admin.LastRoleHolder;
    private static readonly DateTime InvitationSentAt = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [PostgresFact]
    public async Task Capture_OnlyIneligibleOperatorsRemain_RefusesDeletionAndRoleRemoval()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        Guid target;
        Guid pending;
        Guid roleId;
        await using (var setup = database.CreateContext())
        {
            roleId = TestRoles.AddOperatorRole(setup);
            target = TestUsers.AddOperator(setup, roleId);
            TestUsers.AddOperator(setup, roleId, emailConfirmed: false);
            pending = TestUsers.AddOperator(setup, roleId, invitedAt: InvitationSentAt);
            await setup.SaveChangesAsync();
        }

        await using var context = database.CreateContext();
        var guard = new PlatformOperatorGuard(context);

        Assert.Equal(DeletionError, (await guard.CaptureForUserDeletionAsync(target, DeletionError)).Error);
        Assert.Equal(RemovalError, (await guard.CaptureForRoleRemovalAsync(target, roleId, RemovalError)).Error);

        // Accepting the invitation makes this confirmed operator eligible
        await context.Users.Where(u => u.Id == pending)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.InvitedAt, (DateTime?)null));

        Assert.True((await guard.CaptureForUserDeletionAsync(target, DeletionError)).IsSuccess);
        Assert.True((await guard.CaptureForRoleRemovalAsync(target, roleId, RemovalError)).IsSuccess);
    }

    [PostgresTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConcurrentChanges_LastTwoEligibleOperators_OnlyOneCommits(
        bool firstRoleOnly, bool secondRoleOnly)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        Guid first;
        Guid second;
        Guid roleId;
        string connectionString;
        await using (var setup = database.CreateContext())
        {
            connectionString = setup.Database.GetConnectionString()
                               ?? throw new InvalidOperationException("The test database has no connection string.");
            roleId = TestRoles.AddOperatorRole(setup);
            first = TestUsers.AddOperator(setup, roleId);
            second = TestUsers.AddOperator(setup, roleId);
            TestUsers.AddOperator(setup, roleId, invitedAt: InvitationSentAt);
            await setup.SaveChangesAsync();
        }

        // Without a retrying strategy, so the serialization failure surfaces instead of being retried
        await using var one = CreateContextWithoutRetry(connectionString);
        await using var two = CreateContextWithoutRetry(connectionString);
        await using var txOne = await one.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        await using var txTwo = await two.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var guardOne = new PlatformOperatorGuard(one);
        var guardTwo = new PlatformOperatorGuard(two);

        Task<Result<PlatformOperatorCapture>> CaptureAsync(PlatformOperatorGuard guard, Guid userId, bool roleOnly) =>
            roleOnly
                ? guard.CaptureForRoleRemovalAsync(userId, roleId, RemovalError)
                : guard.CaptureForUserDeletionAsync(userId, DeletionError);

        // Each sees the other eligible operator, so both captures pass
        var captureOne = await CaptureAsync(guardOne, first, firstRoleOnly);
        var captureTwo = await CaptureAsync(guardTwo, second, secondRoleOnly);
        Assert.True(captureOne.IsSuccess);
        Assert.True(captureTwo.IsSuccess);

        await RemoveOperatorAsync(one, first, firstRoleOnly);
        await RemoveOperatorAsync(two, second, secondRoleOnly);

        Assert.True((await guardOne.RecheckAsync(captureOne.Value)).IsSuccess);
        await txOne.CommitAsync();

        var conflict = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await guardTwo.RecheckAsync(captureTwo.Value);
            await txTwo.CommitAsync();
        });
        Assert.Equal(PostgresErrorCodes.SerializationFailure, FindPostgresException(conflict)?.SqlState);

        await using var verify = database.CreateContext();
        Assert.Equal(firstRoleOnly, await verify.Users.AnyAsync(u => u.Id == first));
        Assert.False(await verify.UserRoles.AnyAsync(ur => ur.UserId == first));
        Assert.True(await verify.Users.AnyAsync(u => u.Id == second));
        Assert.True(await verify.UserRoles.AnyAsync(ur => ur.UserId == second));

        // A fresh attempt, as the retrying strategy would make, now refuses with the stable error
        var retry = await CaptureAsync(new PlatformOperatorGuard(verify), second, secondRoleOnly);
        Assert.Equal(secondRoleOnly ? RemovalError : DeletionError, retry.Error);
    }

    private static MyProjectDbContext CreateContextWithoutRetry(string connectionString) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(connectionString).Options);

    private static async Task RemoveOperatorAsync(MyProjectDbContext context, Guid userId, bool roleOnly)
    {
        Assert.Equal(1, await context.UserRoles.Where(ur => ur.UserId == userId).ExecuteDeleteAsync());
        if (!roleOnly)
        {
            Assert.Equal(1, await context.Users.Where(u => u.Id == userId).ExecuteDeleteAsync());
        }
    }

    private static PostgresException? FindPostgresException(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is PostgresException postgres)
            {
                return postgres;
            }
        }

        return null;
    }
}
