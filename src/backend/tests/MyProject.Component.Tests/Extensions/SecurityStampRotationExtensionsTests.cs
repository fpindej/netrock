using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Hybrid;
using MyProject.Application.Caching.Constants;
using MyProject.Application.Identity.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Extensions;

/// <summary>
/// The holder rotation runs on an InMemory context with a <see cref="ConcurrentUserWriteInterceptor"/>
/// over a shared store, so another context can emulate a concurrent request writing a holder.
/// </summary>
public class SecurityStampRotationExtensionsTests : IDisposable
{
    private const string OriginalStamp = "original-stamp";

    private readonly InMemoryDatabaseRoot _databaseRoot = new();
    private readonly string _databaseName = Guid.NewGuid().ToString();
    private readonly ConcurrentUserWriteInterceptor _concurrentUserWrites = new();
    private readonly MyProjectDbContext _dbContext;

    public SecurityStampRotationExtensionsTests()
    {
        _dbContext = TestDbContextFactory.Create(_databaseName, _databaseRoot, _concurrentUserWrites);
    }

    public void Dispose() => _dbContext.Dispose();

    [Fact]
    public async Task RotateRoleHolderStamps_SavesNewStampsForHoldersOnly()
    {
        var role = TestRoles.Seed(_dbContext, "Ops");
        var holderId = AddUser(role.Id);
        var otherHolderId = AddUser(role.Id);
        var bystanderId = AddUser();
        await _dbContext.SaveChangesAsync();

        var rotated = await _dbContext.RotateRoleHolderStampsAsync(role.Id, CancellationToken.None);

        Assert.Equal(new[] { holderId, otherHolderId }.Order(), rotated.Order());
        foreach (var userId in rotated)
        {
            var holder = ReadUser(userId);
            Assert.Matches("^[A-Z2-7]{32}$", holder.SecurityStamp!);
            Assert.NotEqual(OriginalStamp, holder.ConcurrencyStamp);
        }

        Assert.Equal(OriginalStamp, ReadUser(bystanderId).SecurityStamp);
        // Saved holders are no longer tracked, and nothing is left pending
        Assert.DoesNotContain(_dbContext.ChangeTracker.Entries<ApplicationUser>(), e => rotated.Contains(e.Entity.Id));
        Assert.False(_dbContext.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task RotateRoleHolderStamps_RoleWithoutHolders_ReturnsEmpty()
    {
        var role = TestRoles.Seed(_dbContext, "Ops");
        AddUser();
        await _dbContext.SaveChangesAsync();

        var rotated = await _dbContext.RotateRoleHolderStampsAsync(role.Id, CancellationToken.None);

        Assert.Empty(rotated);
        Assert.Equal(0, _concurrentUserWrites.Saves);
    }

    [Fact]
    public async Task RotateRoleHolderStamps_HoldersChangingInEveryChunk_ResavesOnlyTheirChunk()
    {
        // 1000 holders are read and saved in two chunks. Two saves of each chunk conflict, each on
        // a different holder: more conflicts than a whole role change gets attempts, absorbed
        // chunk by chunk without saving the other chunk again
        var role = TestRoles.Seed(_dbContext, "Ops");
        var holderIds = Enumerable.Range(0, 1000).Select(_ => AddUser(role.Id)).ToList();
        await _dbContext.SaveChangesAsync();
        _concurrentUserWrites.ConflictOnSaves(ConcurrentlyFailSignIn, 1, 2, 4, 5);

        var rotated = await _dbContext.RotateRoleHolderStampsAsync(role.Id, CancellationToken.None);

        Assert.Equal(holderIds.Order(), rotated.Order());
        Assert.Equal(4, _concurrentUserWrites.Conflicts);
        Assert.Equal(6, _concurrentUserWrites.Saves);
        var users = Read(c => c.Users.AsNoTracking().ToList());
        Assert.All(users, user => Assert.NotEqual(OriginalStamp, user.SecurityStamp));
        // Four different holders changed concurrently: their writes are kept and they are rotated
        Assert.Equal(4, users.Count(user => user.AccessFailedCount == 1));
    }

    [Fact]
    public async Task RotateRoleHolderStamps_ChunkKeepsConflicting_ThrowsAfterThreeSaves()
    {
        var role = TestRoles.Seed(_dbContext, "Ops");
        var holderId = AddUser(role.Id);
        await _dbContext.SaveChangesAsync();
        _concurrentUserWrites.ConflictOnNextSaves(ConcurrentlyFailSignIn, saves: int.MaxValue);

        await Assert.ThrowsAnyAsync<DbUpdateConcurrencyException>(
            () => _dbContext.RotateRoleHolderStampsAsync(role.Id, CancellationToken.None));

        // The caller (CommitRoleChangeAsync) restarts the whole change from here
        Assert.Equal(3, _concurrentUserWrites.Saves);
        Assert.Equal(OriginalStamp, ReadUser(holderId).SecurityStamp);
    }

    [Fact]
    public async Task RotateRoleHolderStamps_ConflictOnTheRoleChange_IsNotRetriedInTheChunk()
    {
        // The first save also carries the staged role change. A conflict there (its claim was
        // deleted concurrently) cannot be fixed by reading the holders again, so it reaches the
        // caller, which restarts the whole change from fresh rows
        var role = TestRoles.Seed(_dbContext, "Ops");
        AddUser(role.Id);
        var claim = new IdentityRoleClaim<Guid>
        {
            RoleId = role.Id,
            ClaimType = AppPermissions.ClaimType,
            ClaimValue = AppPermissions.Users.View
        };
        _dbContext.RoleClaims.Add(claim);
        await _dbContext.SaveChangesAsync();
        await using (var other = TestDbContextFactory.Create(_databaseName, _databaseRoot))
        {
            other.RoleClaims.Remove(await other.RoleClaims.SingleAsync());
            await other.SaveChangesAsync();
        }

        _dbContext.RoleClaims.Remove(claim);

        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(
            () => _dbContext.RotateRoleHolderStampsAsync(role.Id, CancellationToken.None));

        Assert.Same(claim, Assert.Single(exception.Entries).Entity);
        Assert.Equal(1, _concurrentUserWrites.Saves);
    }

    [Fact]
    public async Task EvictUserAuthCaches_EvictsBothEntriesOncePerUserWithoutCancellation()
    {
        var hybridCache = Substitute.For<HybridCache>();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        await hybridCache.EvictUserAuthCachesAsync([first, second, first]);

        foreach (var userId in new[] { first, second })
        {
            await hybridCache.Received(1).RemoveAsync(CacheKeys.SecurityStamp(userId), CancellationToken.None);
            await hybridCache.Received(1).RemoveAsync(CacheKeys.User(userId), CancellationToken.None);
        }

        Assert.Equal(4, hybridCache.ReceivedCalls().Count());
    }

    private Guid AddUser(params Guid[] roleIds)
    {
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = $"{Guid.NewGuid():N}@example.com",
            SecurityStamp = OriginalStamp,
            ConcurrencyStamp = OriginalStamp
        };
        _dbContext.Users.Add(user);

        foreach (var roleId in roleIds)
        {
            _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = user.Id, RoleId = roleId });
        }

        return user.Id;
    }

    /// <summary>Reads persisted state through a fresh context on the shared store.</summary>
    private T Read<T>(Func<MyProjectDbContext, T> read)
    {
        using var context = TestDbContextFactory.Create(_databaseName, _databaseRoot);
        return read(context);
    }

    private ApplicationUser ReadUser(Guid userId) => Read(c => c.Users.AsNoTracking().Single(u => u.Id == userId));

    /// <summary>
    /// A failed sign-in of the user committed by another request: it bumps the failed-access count
    /// and, like every Identity user update, the concurrency stamp.
    /// </summary>
    private async Task ConcurrentlyFailSignIn(Guid userId)
    {
        await using var other = TestDbContextFactory.Create(_databaseName, _databaseRoot);
        var user = await other.Users.SingleAsync(u => u.Id == userId);
        user.AccessFailedCount++;
        user.ConcurrencyStamp = Guid.NewGuid().ToString();
        await other.SaveChangesAsync();
    }
}
