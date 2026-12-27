using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Cookies;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Authentication;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Application.Identity;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Authentication.Services.ExternalProviders;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// First external sign-in against a real PostgreSQL database with a real Identity <see cref="UserManager{TUser}"/> and
/// the retrying execution strategy production uses. A step failing after the user row was saved leaves no user or login
/// behind, and a new account holds no global role, although the built-in User role exists.
/// </summary>
public class ExternalAuthServiceCreateUserPostgresTests
{
    private const string Provider = "Google";
    private const string ProviderKey = "google-123";
    private const string Email = "external-rollback@example.com";
    private const string RedirectUri = "https://example.com/oauth/callback";

    private readonly FakeTimeProvider _timeProvider = new(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly IAuditService _auditService = Substitute.For<IAuditService>();
    private readonly ITokenSessionService _tokenSessionService = Substitute.For<ITokenSessionService>();

    public ExternalAuthServiceCreateUserPostgresTests()
    {
        _tokenSessionService
            // An external sign-in never supplies verified sign-in proof: any proof gets no tokens.
            .GenerateTokensAsync(Arg.Any<ApplicationUser>(), Arg.Any<bool>(), Arg.Any<bool>(),
                Arg.Is<DateTimeOffset?>(proof => proof == null))
            .Returns(new AuthenticationOutput("test-access-token", "test-refresh-token"));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleCallback_ProtectionChangesBeforeAutoLinkSave_PreservesInvitationAndRejectsRetry(
        bool enableTwoFactor)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var invitedAt = _timeProvider.GetUtcNow().UtcDateTime;
        var role = TestRoles.CreatePlatform("Support");
        await using (var seed = database.CreateContext())
        {
            seed.Roles.Add(role);
            using var users = new ScriptedUserManager(seed);
            var user = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = Email,
                Email = Email,
                EmailConfirmed = true,
                InvitedAt = invitedAt
            };
            Assert.True((await users.CreateAsync(user)).Succeeded);
        }

        // Pause Identity's link save after both the email match and the platform role check.
        var hold = new HeldCommand("UPDATE auth.\"Users\"");
        await using var context = database.CreateContext(hold);
        using var userManager = new ScriptedUserManager(context);
        var callback = HandleCallbackAsync(CreateService(userManager, context), database);
        try
        {
            await hold.Reached.WaitAsync(TimeSpan.FromSeconds(15));
            await using var other = database.CreateContext();
            using var users = new ScriptedUserManager(other);
            var user = await other.Users.SingleAsync();
            var update = enableTwoFactor
                ? await users.SetTwoFactorEnabledAsync(user, true)
                : await users.AddToRoleAsync(user, role.Name!);
            Assert.True(update.Succeeded);
        }
        finally
        {
            hold.Release();
        }

        Assert.Equal(ErrorMessages.ExternalAuth.ProviderError, (await callback).Error);
        await using var fresh = database.CreateContext();
        using var retryUsers = new ScriptedUserManager(fresh);
        var retry = await HandleCallbackAsync(CreateService(retryUsers, fresh), database);
        Assert.Equal(ErrorMessages.ExternalAuth.EmailNotVerified, retry.Error);

        await using var verify = database.CreateContext();
        Assert.Equal(invitedAt, (await verify.Users.SingleAsync()).InvitedAt);
        Assert.Empty(await verify.UserLogins.ToListAsync());
        await AssertSideEffectCountAsync(0);
    }

    [PostgresFact]
    public async Task HandleCallback_FailsAfterUserSaved_RollsBackUserAndAllowsSigningInAgain()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        userManager.AfterCreate = () => Task.FromResult(IdentityResult.Failed(new IdentityError { Code = "CreateError" }));

        var failed = await HandleCallbackAsync(sut, database);

        Assert.Equal(ErrorMessages.ExternalAuth.ProviderError, failed.Error);
        Assert.Equal(ErrorType.Validation, failed.ErrorType);
        await AssertNothingCreatedAsync(database);

        userManager.AfterCreate = null;

        await AssertCreatedOnceAsync(database, await HandleCallbackAsync(sut, database));
    }

    [PostgresFact]
    public async Task HandleCallback_AddLoginFails_RollsBackUserAndAllowsSigningInAgain()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        userManager.AfterAddLogin = () => Task.FromResult(IdentityResult.Failed(new IdentityError { Code = "LoginError" }));

        var failed = await HandleCallbackAsync(sut, database);

        Assert.Equal(ErrorMessages.ExternalAuth.ProviderError, failed.Error);
        await AssertNothingCreatedAsync(database);

        userManager.AfterAddLogin = null;

        await AssertCreatedOnceAsync(database, await HandleCallbackAsync(sut, database));
    }

    [PostgresFact]
    public async Task HandleCallback_AddLoginThrows_RollsBackUserAndLoginAndAllowsSigningInAgain()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        // Identity saved both the user and the login row before the failure
        userManager.AfterAddLogin = () => throw new InvalidOperationException("simulated failure after login");

        await Assert.ThrowsAsync<InvalidOperationException>(() => HandleCallbackAsync(sut, database));
        await AssertNothingCreatedAsync(database);

        userManager.AfterAddLogin = null;

        await AssertCreatedOnceAsync(database, await HandleCallbackAsync(sut, database));
    }

    [PostgresFact]
    public async Task HandleCallback_TransientFailureBeforeCommit_RetriesWithANewUser()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        var attempts = 0;
        userManager.AfterAddLogin = () => ++attempts == 1
            ? throw FailFirstCommitAfterSuccessInterceptor.CreateTransientException()
            : Task.FromResult(IdentityResult.Success);

        var result = await HandleCallbackAsync(sut, database);

        Assert.Equal(2, attempts);
        await AssertCreatedOnceAsync(database, result);
    }

    [PostgresFact]
    public async Task HandleCallback_CommitSucceedsButReportsTransientFailure_CompletesOnce()
    {
        var commitFailure = new FailFirstCommitAfterSuccessInterceptor();
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext(commitFailure);
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        var result = await HandleCallbackAsync(sut, database);

        Assert.True(commitFailure.Fired);
        await AssertCreatedOnceAsync(database, result);
    }

    private async Task<Result<ExternalCallbackOutput>> HandleCallbackAsync(
        ExternalAuthService sut, IdentityPostgresDatabase database)
    {
        var plainToken = $"test-state-{Guid.NewGuid():N}";
        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;

        await using (var seed = database.CreateContext())
        {
            seed.ExternalAuthStates.Add(new ExternalAuthState
            {
                Id = Guid.NewGuid(),
                Token = HashHelper.Sha256(plainToken),
                Provider = Provider,
                RedirectUri = RedirectUri,
                CreatedAt = utcNow,
                ExpiresAt = utcNow.AddMinutes(10)
            });
            await seed.SaveChangesAsync();
        }

        return await sut.HandleCallbackAsync(
            new ExternalCallbackInput("code", plainToken), useCookies: false, CancellationToken.None);
    }

    private ExternalAuthService CreateService(UserManager<ApplicationUser> userManager, MyProjectDbContext context)
    {
        var provider = Substitute.For<IExternalAuthProvider>();
        provider.Name.Returns(Provider);
        provider.ExchangeCodeAsync(
                Arg.Any<ProviderCredentials>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ExternalUserInfo(ProviderKey, Email, EmailVerified: true, "Jane", "Doe"));

        var providerConfigService = Substitute.For<IProviderConfigService>();
        providerConfigService.GetCredentialsAsync(Provider, Arg.Any<CancellationToken>())
            .Returns(new ProviderCredentialsOutput("client-id", "client-secret"));

        return new ExternalAuthService(
            userManager,
            _timeProvider,
            Substitute.For<IUserContext>(),
            _auditService,
            Substitute.For<HybridCache>(),
            _tokenSessionService,
            Substitute.For<ICookieService>(),
            Options.Create(new ExternalAuthOptions { AllowedRedirectUris = [RedirectUri] }),
            [provider],
            providerConfigService,
            Substitute.For<ILogger<ExternalAuthService>>(),
            context,
            new RoleAuthorityResolver(context));
    }

    private async Task AssertNothingCreatedAsync(IdentityPostgresDatabase database)
    {
        await using var verify = database.CreateContext();
        Assert.Empty(await verify.Users.ToListAsync());
        Assert.Empty(await verify.UserLogins.ToListAsync());
        Assert.Empty(await verify.UserRoles.ToListAsync());
        await AssertSideEffectCountAsync(0);
    }

    private async Task AssertCreatedOnceAsync(
        IdentityPostgresDatabase database, Result<ExternalCallbackOutput> result)
    {
        Assert.True(result.IsSuccess);
        Assert.True(result.Value.IsNewUser);

        await using var verify = database.CreateContext();
        var user = Assert.Single(await verify.Users.ToListAsync());
        var login = Assert.Single(await verify.UserLogins.ToListAsync());
        Assert.Equal((user.Id, Provider, ProviderKey), (login.UserId, login.LoginProvider, login.ProviderKey));
        Assert.Empty(await verify.UserRoles.ToListAsync());
        await GlobalAuthorityAssertions.AssertNoGlobalAuthorityAsync(verify, user.Id);
        await _tokenSessionService.Received(1).GenerateTokensAsync(
            Arg.Is<ApplicationUser>(u => u.Id == user.Id), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Is<DateTimeOffset?>(proof => proof == null));
        await AssertSideEffectCountAsync(1);
    }

    private async Task AssertSideEffectCountAsync(int count)
    {
        await _tokenSessionService.Received(count).GenerateTokensAsync(
            Arg.Any<ApplicationUser>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<DateTimeOffset?>());
        await _auditService.Received(count).LogAsync(
            AuditActions.ExternalAccountCreated,
            userId: Arg.Any<Guid?>(),
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());
    }
}
