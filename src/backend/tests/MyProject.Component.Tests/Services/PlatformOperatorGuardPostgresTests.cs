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
/// SQL, and two serializable deletions of the last two eligible operators cannot both commit while a
/// pending operator remains.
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

        // Once the invitation is accepted, the formerly pending operator keeps the platform recoverable
        await context.Users.Where(u => u.Id == pending)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.InvitedAt, (DateTime?)null));

        Assert.True((await guard.CaptureForUserDeletionAsync(target, DeletionError)).IsSuccess);
        Assert.True((await guard.CaptureForRoleRemovalAsync(target, roleId, RemovalError)).IsSuccess);
    }

    [PostgresFact]
    public async Task ConcurrentDeletions_LastTwoEligibleOperators_OnlyOneCommits()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        Guid first;
        Guid second;
        string connectionString;
        await using (var setup = database.CreateContext())
        {
            connectionString = setup.Database.GetConnectionString()
                               ?? throw new InvalidOperationException("The test database has no connection string.");
            var roleId = TestRoles.AddOperatorRole(setup);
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

        // Each sees the other eligible operator, so both captures pass
        var captureOne = await guardOne.CaptureForUserDeletionAsync(first, DeletionError);
        var captureTwo = await guardTwo.CaptureForUserDeletionAsync(second, DeletionError);
        Assert.True(captureOne.IsSuccess);
        Assert.True(captureTwo.IsSuccess);

        await DeleteUserAsync(one, first);
        await DeleteUserAsync(two, second);

        Assert.True((await guardOne.RecheckAsync(captureOne.Value)).IsSuccess);
        await txOne.CommitAsync();

        var conflict = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await guardTwo.RecheckAsync(captureTwo.Value);
            await txTwo.CommitAsync();
        });
        Assert.Equal(PostgresErrorCodes.SerializationFailure, FindPostgresException(conflict)?.SqlState);

        await using var verify = database.CreateContext();
        Assert.False(await verify.Users.AnyAsync(u => u.Id == first));
        Assert.True(await verify.Users.AnyAsync(u => u.Id == second));
        Assert.True(await verify.UserRoles.AnyAsync(ur => ur.UserId == second));

        // A fresh attempt, as the retrying strategy would make, now refuses with the stable error
        var retry = await new PlatformOperatorGuard(verify).CaptureForUserDeletionAsync(second, DeletionError);
        Assert.Equal(DeletionError, retry.Error);
    }

    private static MyProjectDbContext CreateContextWithoutRetry(string connectionString) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(connectionString).Options);

    private static async Task DeleteUserAsync(MyProjectDbContext context, Guid userId)
    {
        await context.UserRoles.Where(ur => ur.UserId == userId).ExecuteDeleteAsync();
        await context.Users.Where(u => u.Id == userId).ExecuteDeleteAsync();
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
