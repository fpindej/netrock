using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using MyProject.Application.Caching.Constants;
using MyProject.Application.Cookies;
using MyProject.Application.Cookies.Constants;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Avatar;
using MyProject.Application.Features.FileStorage;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Dtos;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Tenancy;
using MyProject.Shared;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Account self-deletion against a real PostgreSQL database, because the InMemory provider has no commit to interrupt.
/// </summary>
public class UserServicePostgresTests
{
    private const string Email = "self-delete@example.com";
    private const string Password = "Password1";

    [PostgresFact]
    public async Task GetActiveSessionCount_CountsDistinctRefreshableSignInsForCallerOnly()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var manager = new ScriptedUserManager(context);
        var user = new ApplicationUser { UserName = "member" };
        var other = new ApplicationUser { UserName = "other" };
        context.Users.AddRange(user, other);
        await context.SaveChangesAsync();
        var caller = Substitute.For<IUserContext>();
        caller.UserId.Returns(user.Id);
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var sut = new UserService(manager, caller, Substitute.For<HybridCache>(), context,
            Substitute.For<ICookieService>(), Substitute.For<IAuditService>(), Substitute.For<IFileStorageService>(),
            Substitute.For<IImageProcessingService>(), new RoleAuthorityResolver(context), new TenantContext(),
            new PlatformOperatorGuard(context), clock, Substitute.For<ILogger<UserService>>());
        var now = clock.GetUtcNow().UtcDateTime;
        var session = Guid.NewGuid();
        RefreshToken Token(Guid? id) => new()
        {
            UserId = user.Id,
            Token = Guid.NewGuid().ToString(),
            CreatedAt = now,
            SessionId = id,
            ExpiredAt = now.AddDays(1)
        };
        var used = Token(Guid.NewGuid());
        used.IsUsed = true;
        var revoked = Token(Guid.NewGuid());
        revoked.IsInvalidated = true;
        var expired = Token(Guid.NewGuid());
        expired.ExpiredAt = now.AddSeconds(-1);
        var another = Token(Guid.NewGuid());
        another.UserId = other.Id;
        context.RefreshTokens.AddRange(Token(session), Token(session), Token(Guid.NewGuid()), Token(null), Token(null),
            used, revoked, expired, another);
        await context.SaveChangesAsync();

        Assert.Equal(3, (await sut.GetActiveSessionCountAsync()).Value);
        clock.Advance(TimeSpan.FromDays(2));
        Assert.Equal(0, (await sut.GetActiveSessionCountAsync()).Value);
    }

    [PostgresFact]
    public Task DeleteAccount_CommitSucceedsButReportsTransientFailure_CompletesOnce() =>
        AssertDeletionSurvivesAsync(lostAcknowledgement: true);

    [PostgresFact]
    public Task DeleteAccount_RequestAbortedDuringCommit_CompletesOnce() =>
        AssertDeletionSurvivesAsync(lostAcknowledgement: false);

    [PostgresFact]
    public async Task DeleteAccount_WorkspaceOwner_RejectedUntilOwnershipIsTransferred()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var user = new ApplicationUser { UserName = Email, Email = Email };
        var successor = new ApplicationUser { UserName = "successor" };
        Assert.True((await userManager.CreateAsync(user, Password)).Succeeded);
        context.Users.Add(successor);
        var (tenant, role, membership, successorMembership) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        context.AddRange(new Workspace { Id = tenant, Name = "Workspace" },
            new WorkspaceRole { TenantId = tenant, Id = role, Name = "Support", NormalizedName = "SUPPORT", Rank = 10 },
            new WorkspaceMembership { TenantId = tenant, Id = membership, UserId = user.Id, IsOwner = true },
            new WorkspaceMembership { TenantId = tenant, Id = successorMembership, UserId = successor.Id },
            new WorkspaceRoleAssignment { TenantId = tenant, MembershipId = membership, RoleId = role },
            new WorkspaceRoleAssignment { TenantId = tenant, MembershipId = successorMembership, RoleId = role });
        await context.SaveChangesAsync();
        var auditService = Substitute.For<IAuditService>();
        var userContext = Substitute.For<IUserContext>();
        userContext.UserId.Returns(user.Id);
        var sut = new UserService(userManager, userContext, Substitute.For<HybridCache>(), context,
            Substitute.For<ICookieService>(), auditService, Substitute.For<IFileStorageService>(),
            Substitute.For<IImageProcessingService>(), new RoleAuthorityResolver(context), new TenantContext(),
            new PlatformOperatorGuard(context), TimeProvider.System,
            Substitute.For<ILogger<UserService>>());

        var rejected = await sut.DeleteAccountAsync(new DeleteAccountInput(Password));

        Assert.Equal(ErrorMessages.User.WorkspaceOwnerCannotDelete, rejected.Error);
        Assert.Empty(await context.AuditEvents.ToListAsync());
        await using (var transfer = database.CreateContext())
        {
            await transfer.Set<WorkspaceMembership>().Where(m => m.TenantId == tenant)
                .ExecuteUpdateAsync(m => m.SetProperty(x => x.IsOwner, x => x.Id == successorMembership));
        }

        var deleted = await sut.DeleteAccountAsync(new DeleteAccountInput(Password));

        Assert.True(deleted.IsSuccess);
        await using var verify = database.CreateContext();
        Assert.False(await verify.Users.AnyAsync(stored => stored.Id == user.Id));
        var remaining = Assert.Single(await verify.Set<WorkspaceMembership>().ToListAsync());
        Assert.Equal((successor.Id, true), (remaining.UserId, remaining.IsOwner));
        Assert.Equal(successorMembership, Assert.Single(await verify.Set<WorkspaceRoleAssignment>().ToListAsync()).MembershipId);
    }

    [PostgresFact]
    public async Task DeleteAccount_OwnerMembershipInsertedConcurrently_RejectsWithoutThrowing()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var user = new ApplicationUser { UserName = Email, Email = Email };
        Assert.True((await userManager.CreateAsync(user, Password)).Succeeded);
        var tenant = Guid.NewGuid();
        context.Add(new Workspace { Id = tenant, Name = "Workspace" });
        await context.SaveChangesAsync();
        var userContext = Substitute.For<IUserContext>();
        userContext.UserId.Returns(user.Id);
        var sut = new UserService(userManager, userContext, Substitute.For<HybridCache>(), context,
            Substitute.For<ICookieService>(), Substitute.For<IAuditService>(), Substitute.For<IFileStorageService>(),
            Substitute.For<IImageProcessingService>(), new RoleAuthorityResolver(context), new TenantContext(),
            new PlatformOperatorGuard(context), TimeProvider.System,
            Substitute.For<ILogger<UserService>>());
        await using var writer = await UncommittedWrite.HoldAsync(database, """
            INSERT INTO auth."WorkspaceMemberships" ("TenantId", "Id", "UserId", "Owner", "Suspended")
            VALUES (@tenant, @membership, @user, true, false)
            """, ("tenant", tenant), ("membership", Guid.NewGuid()), ("user", user.Id));

        var deletion = sut.DeleteAccountAsync(new DeleteAccountInput(Password));
        await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
        await writer.CommitAsync();
        var result = await deletion;

        Assert.Equal(ErrorMessages.User.WorkspaceOwnerCannotDelete, result.Error);
        await using var verify = database.CreateContext();
        Assert.True(await verify.Users.AnyAsync(stored => stored.Id == user.Id));
        Assert.True((await verify.Set<WorkspaceMembership>().SingleAsync()).IsOwner);
    }

    [PostgresFact]
    public async Task DeleteAccount_PasswordChangedAfterRollback_RejectsOriginalPassword()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var setup = database.CreateContext();
        using var manager = new ScriptedUserManager(setup);
        var user = new ApplicationUser { UserName = Email, Email = Email };
        Assert.True((await manager.CreateAsync(user, Password)).Succeeded);
        var interruption = new RollbackBeforeCommitInterceptor(async () =>
        {
            Assert.True((await manager.ChangePasswordAsync(user, Password, "Replacement2")).Succeeded);
        });
        await using var context = database.CreateContext(interruption);
        using var userManager = new ScriptedUserManager(context);
        var userContext = Substitute.For<IUserContext>();
        userContext.UserId.Returns(user.Id);
        var sut = new UserService(userManager, userContext, Substitute.For<HybridCache>(), context,
            Substitute.For<ICookieService>(), Substitute.For<IAuditService>(), Substitute.For<IFileStorageService>(),
            Substitute.For<IImageProcessingService>(), new RoleAuthorityResolver(context), new TenantContext(),
            new PlatformOperatorGuard(context), TimeProvider.System,
            Substitute.For<ILogger<UserService>>());

        var result = await sut.DeleteAccountAsync(new DeleteAccountInput(Password));

        Assert.Equal(ErrorMessages.User.DeleteInvalidPassword, result.Error);
        await using var verify = database.CreateContext();
        Assert.True(await verify.Users.AnyAsync(u => u.Id == user.Id));
        Assert.Empty(await verify.AuditEvents.ToListAsync());
    }

    private static async Task AssertDeletionSurvivesAsync(bool lostAcknowledgement)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        using var interruption = new CommitInterruption(lostAcknowledgement);
        await using var context = database.CreateContext(interruption.Interceptors);
        using var userManager = new ScriptedUserManager(context);
        var user = new ApplicationUser { UserName = Email, Email = Email };
        Assert.True((await userManager.CreateAsync(user, Password)).Succeeded);
        context.UserRoles.Add(new IdentityUserRole<Guid> { UserId = user.Id, RoleId = database.UserRoleId });
        await context.SaveChangesAsync();

        var auditService = Substitute.For<IAuditService>();
        var cookieService = Substitute.For<ICookieService>();
        var hybridCache = Substitute.For<HybridCache>();
        var userContext = Substitute.For<IUserContext>();
        userContext.UserId.Returns(user.Id);
        var sut = new UserService(userManager, userContext, hybridCache, context, cookieService, auditService,
            Substitute.For<IFileStorageService>(), Substitute.For<IImageProcessingService>(),
            new RoleAuthorityResolver(context), new TenantContext(), new PlatformOperatorGuard(context),
            TimeProvider.System, Substitute.For<ILogger<UserService>>());
        interruption.Arm();

        var result = await sut.DeleteAccountAsync(new DeleteAccountInput(Password), interruption.RequestToken);

        Assert.True(result.IsSuccess);
        interruption.AssertHappened();
        await using var verify = database.CreateContext();
        Assert.False(await verify.Users.AnyAsync(stored => stored.Id == user.Id));
        var audit = Assert.Single(await verify.AuditEvents.ToListAsync());
        Assert.Equal(AuditActions.AccountDeletion, audit.Action);
        Assert.Equal(user.Id, audit.UserId);
        Assert.Null(audit.TargetEntityId);
        await hybridCache.Received(1).RemoveAsync(CacheKeys.SecurityStamp(user.Id), CancellationToken.None);
        cookieService.Received(1).DeleteCookie(CookieNames.AccessToken);
    }
}
