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
        await auditService.Received(1).LogAsync(AuditActions.AccountDeletion, user.Id, Arg.Any<string?>(),
            Arg.Any<Guid?>(), Arg.Any<string?>(), CancellationToken.None);
        await hybridCache.Received(1).RemoveAsync(CacheKeys.SecurityStamp(user.Id), CancellationToken.None);
        cookieService.Received(1).DeleteCookie(CookieNames.AccessToken);
    }
}
