using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Email;
using MyProject.Application.Features.Email.Models;
using MyProject.Application.Features.FileStorage;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Admin.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Email.Options;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Admin user creation against a real PostgreSQL database with a real Identity <see cref="UserManager{TUser}"/>
/// and the retrying execution strategy production uses. The InMemory provider ignores transactions, so only a
/// relational database can show that a failed role step leaves no user behind.
/// </summary>
public class AdminServiceCreateUserPostgresTests
{
    private const string Email = "admin-create-rollback@example.com";

    private readonly Guid _callerId = Guid.NewGuid();
    private readonly ITemplatedEmailSender _templatedEmailSender = Substitute.For<ITemplatedEmailSender>();
    private readonly IAuditService _auditService = Substitute.For<IAuditService>();

    [PostgresFact]
    public async Task CreateUser_RoleAssignFails_RollsBackUserAndAllowsCreatingAgain()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        // Fail after Identity saved the role row, so the rollback must remove both rows
        userManager.AfterAddToRole = () => Task.FromResult(IdentityResult.Failed(new IdentityError { Code = "RoleError" }));

        var failed = await sut.CreateUserAsync(_callerId, CreateInput());

        Assert.Equal(ErrorMessages.Admin.CreateUserFailed, failed.Error);
        Assert.Equal(ErrorType.Validation, failed.ErrorType);
        await AssertNothingCreatedAsync(database);

        userManager.AfterAddToRole = null;

        var retried = await sut.CreateUserAsync(_callerId, CreateInput());

        Assert.True(retried.IsSuccess);
        await AssertCreatedOnceAsync(database, retried.Value);
    }

    [PostgresFact]
    public async Task CreateUser_RoleAssignThrows_RollsBackUserAndAllowsCreatingAgain()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        userManager.AfterAddToRole = () => throw new InvalidOperationException("simulated role failure");

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.CreateUserAsync(_callerId, CreateInput()));
        await AssertNothingCreatedAsync(database);

        userManager.AfterAddToRole = null;

        var retried = await sut.CreateUserAsync(_callerId, CreateInput());

        Assert.True(retried.IsSuccess);
        await AssertCreatedOnceAsync(database, retried.Value);
    }

    [PostgresFact]
    public async Task CreateUser_TransientFailureBeforeCommit_RetriesWithANewUser()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        var attempts = 0;
        userManager.AfterAddToRole = () => ++attempts == 1
            ? throw FailFirstCommitAfterSuccessInterceptor.CreateTransientException()
            : Task.FromResult(IdentityResult.Success);

        var result = await sut.CreateUserAsync(_callerId, CreateInput());

        Assert.True(result.IsSuccess);
        Assert.Equal(2, attempts);
        await AssertCreatedOnceAsync(database, result.Value);
    }

    [PostgresFact]
    public async Task CreateUser_CommitSucceedsButReportsTransientFailure_CompletesOnce()
    {
        var commitFailure = new FailFirstCommitAfterSuccessInterceptor();
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext(commitFailure);
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        var result = await sut.CreateUserAsync(_callerId, CreateInput());

        Assert.True(commitFailure.Fired);
        Assert.True(result.IsSuccess);
        await AssertCreatedOnceAsync(database, result.Value);
    }

    private static CreateUserInput CreateInput() => new(Email, "Jane", "Doe");

    private AdminService CreateService(UserManager<ApplicationUser> userManager, MyProjectDbContext context)
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
        var authOptions = Options.Create(new AuthenticationOptions
        {
            Jwt = new AuthenticationOptions.JwtOptions
            {
                Key = "ThisIsATestSigningKeyThatIsAtLeast64CharactersLongForTestFixtures!",
                Issuer = "test-issuer",
                Audience = "test-audience"
            }
        });

        return new AdminService(
            userManager,
            IdentityMockHelpers.CreateMockRoleManager(),
            context,
            Substitute.For<HybridCache>(),
            timeProvider,
            _templatedEmailSender,
            new EmailTokenService(context, timeProvider, authOptions),
            _auditService,
            new RoleAuthorityResolver(context),
            new TenantContext(),
            new PlatformOperatorGuard(context),
            Substitute.For<IFileStorageService>(),
            authOptions,
            Options.Create(new EmailOptions { FrontendBaseUrl = "https://test.example.com" }),
            Substitute.For<ILogger<AdminService>>());
    }

    /// <summary>Asserts on a fresh context that no user, role assignment or email token was left behind.</summary>
    private async Task AssertNothingCreatedAsync(IdentityPostgresDatabase database)
    {
        await using var verify = database.CreateContext();
        Assert.Empty(await verify.Users.ToListAsync());
        Assert.Empty(await verify.UserRoles.ToListAsync());
        Assert.Empty(await verify.EmailTokens.ToListAsync());
        await _templatedEmailSender.DidNotReceive().SendSafeAsync(
            Arg.Any<string>(), Arg.Any<InvitationModel>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await AssertAuditCountAsync(0);
    }

    /// <summary>
    /// Asserts on a fresh context that exactly one user exists, holds the default role, and got exactly one
    /// invitation email and one audit entry.
    /// </summary>
    private async Task AssertCreatedOnceAsync(IdentityPostgresDatabase database, Guid userId)
    {
        await using var verify = database.CreateContext();
        var user = Assert.Single(await verify.Users.ToListAsync());
        Assert.Equal(userId, user.Id);
        var userRole = Assert.Single(await verify.UserRoles.ToListAsync());
        Assert.Equal(userId, userRole.UserId);
        Assert.Equal(database.UserRoleId, userRole.RoleId);
        Assert.Equal(userId, Assert.Single(await verify.EmailTokens.ToListAsync()).UserId);
        await _templatedEmailSender.Received(1).SendSafeAsync(
            Arg.Any<string>(), Arg.Any<InvitationModel>(), Email, Arg.Any<CancellationToken>());
        await AssertAuditCountAsync(1);
    }

    private async Task AssertAuditCountAsync(int count) =>
        await _auditService.Received(count).LogAsync(
            AuditActions.AdminCreateUser,
            userId: Arg.Any<Guid?>(),
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());
}
