using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Application.Features.Email;
using MyProject.Application.Features.Email.Models;
using MyProject.Application.Identity;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Email.Options;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Telemetry;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Registration against a real PostgreSQL database with a real Identity <see cref="UserManager{TUser}"/> and the
/// retrying execution strategy production uses. The InMemory provider ignores transactions, so only a relational
/// database can show that a step failing after the user row was saved leaves no user behind. A new account holds no
/// global role, although the built-in User role exists. Each test runs in its own
/// <see cref="IdentityPostgresDatabase"/>.
/// </summary>
public class AuthenticationServiceRegisterPostgresTests
{
    private const string Email = "register-rollback@example.com";
    private const string Password = "Password1";

    private readonly ITemplatedEmailSender _templatedEmailSender = Substitute.For<ITemplatedEmailSender>();
    private readonly IAuditService _auditService = Substitute.For<IAuditService>();

    [PostgresFact]
    public async Task Register_FailsAfterUserSaved_RollsBackUserAndAllowsRegisteringAgain()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        // Fail after Identity saved the user row, so only the rollback can remove it
        userManager.AfterCreate = () => Task.FromResult(IdentityResult.Failed(new IdentityError { Code = "CreateError" }));

        var failed = await sut.Register(CreateInput());

        Assert.Equal(ErrorMessages.Auth.RegistrationInvalid, failed.Error);
        await AssertNoRegistrationAsync(database);

        userManager.AfterCreate = null;

        var retried = await sut.Register(CreateInput());

        Assert.True(retried.IsSuccess);
        await AssertSingleRegistrationAsync(database, retried.Value);
    }

    [PostgresFact]
    public async Task Register_ThrowsAfterUserSaved_RollsBackUserAndAllowsRegisteringAgain()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        userManager.AfterCreate = () => throw new InvalidOperationException("simulated failure after create");

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.Register(CreateInput()));
        await AssertNoRegistrationAsync(database);

        userManager.AfterCreate = null;

        var retried = await sut.Register(CreateInput());

        Assert.True(retried.IsSuccess);
        await AssertSingleRegistrationAsync(database, retried.Value);
    }

    [PostgresFact]
    public async Task Register_TransientFailureBeforeCommit_RetriesWithANewUser()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        var attempts = 0;
        userManager.AfterCreate = () => ++attempts == 1
            ? throw FailFirstCommitAfterSuccessInterceptor.CreateTransientException()
            : Task.FromResult(IdentityResult.Success);

        var result = await sut.Register(CreateInput());

        Assert.True(result.IsSuccess);
        Assert.Equal(2, attempts);
        await AssertSingleRegistrationAsync(database, result.Value);
    }

    [PostgresFact]
    public async Task Register_CommitSucceedsButReportsTransientFailure_CompletesOnce()
    {
        var commitFailure = new FailFirstCommitAfterSuccessInterceptor();
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext(commitFailure);
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        var result = await sut.Register(CreateInput());

        Assert.True(commitFailure.Fired);
        Assert.True(result.IsSuccess);
        await AssertSingleRegistrationAsync(database, result.Value);
    }

    [PostgresFact]
    public async Task Register_SameEmailRegisteredMeanwhile_AnswersLikeANewAccount()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var otherId = Guid.Empty;
        var registerMeanwhile = new RunOnceBeforeSaveInterceptor(
            pending => pending.ChangeTracker.Entries<ApplicationUser>().Any(), async () =>
            {
                await using var otherContext = database.CreateContext();
                using var otherUserManager = new ScriptedUserManager(otherContext);
                otherId = (await CreateService(otherUserManager, otherContext).Register(CreateInput())).Value;
            });
        await using var context = database.CreateContext(registerMeanwhile);
        using var userManager = new ScriptedUserManager(context);

        var result = await CreateService(userManager, context).Register(CreateInput());

        Assert.True(registerMeanwhile.Ran);
        Assert.True(result.IsSuccess);
        Assert.NotEqual(otherId, result.Value);
        await _templatedEmailSender.Received(1).SendSafeAsync(EmailTemplateNames.AccountExists,
            Arg.Any<AccountExistsModel>(), Email, CancellationToken.None);
        await AssertSingleRegistrationAsync(database, otherId);
    }

    private static RegisterInput CreateInput() => new(Email, Password, "Jane", "Doe", null);

    private AuthenticationService CreateService(UserManager<ApplicationUser> userManager, MyProjectDbContext context)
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
        var emailOptions = Options.Create(new EmailOptions
        {
            FromAddress = "noreply@test.com",
            FromName = "Test",
            FrontendBaseUrl = "https://test.example.com"
        });

        return new AuthenticationService(
            userManager,
            IdentityMockHelpers.CreateMockSignInManager(userManager),
            timeProvider,
            Substitute.For<IUserContext>(),
            _templatedEmailSender,
            new EmailTokenService(context, timeProvider, authOptions),
            _auditService,
            Substitute.For<ITokenSessionService>(),
            authOptions,
            emailOptions,
            Substitute.For<ILogger<AuthenticationService>>(),
            context,
            new AuthenticationMetrics(new TestMeterFactory()));
    }

    /// <summary>Asserts on a fresh context that no user, role assignment or email token exists.</summary>
    private async Task AssertNoRegistrationAsync(IdentityPostgresDatabase database)
    {
        await using var verify = database.CreateContext();
        Assert.Empty(await verify.Users.ToListAsync());
        Assert.Empty(await verify.UserRoles.ToListAsync());
        Assert.Empty(await verify.EmailTokens.ToListAsync());
        await _templatedEmailSender.DidNotReceive().SendSafeAsync(
            Arg.Any<string>(), Arg.Any<VerifyEmailModel>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await AssertRegisterAuditCountAsync(0);
    }

    /// <summary>
    /// Asserts on a fresh context that exactly one user exists, holds no global role or authority, and got exactly one
    /// verification email and one Register audit entry.
    /// </summary>
    private async Task AssertSingleRegistrationAsync(IdentityPostgresDatabase database, Guid userId)
    {
        await using var verify = database.CreateContext();
        var user = Assert.Single(await verify.Users.ToListAsync());
        Assert.Equal(userId, user.Id);
        Assert.Empty(await verify.UserRoles.ToListAsync());
        await GlobalAuthorityAssertions.AssertNoGlobalAuthorityAsync(verify, userId);
        Assert.Single(await verify.EmailTokens.ToListAsync());
        await _templatedEmailSender.Received(1).SendSafeAsync(
            Arg.Any<string>(), Arg.Any<VerifyEmailModel>(), Email, Arg.Any<CancellationToken>());
        await AssertRegisterAuditCountAsync(1);
    }

    private async Task AssertRegisterAuditCountAsync(int count) =>
        await _auditService.Received(count).LogAsync(
            AuditActions.Register,
            userId: Arg.Any<Guid?>(),
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());
}
