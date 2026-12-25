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
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// First external sign-in against a real PostgreSQL database with a real Identity <see cref="UserManager{TUser}"/>
/// and the retrying execution strategy production uses. The InMemory provider ignores transactions, so only a
/// relational database can show that a failed step leaves no user or external login behind.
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
            .GenerateTokensAsync(Arg.Any<ApplicationUser>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new AuthenticationOutput("test-access-token", "test-refresh-token"));
    }

    [PostgresFact]
    public async Task HandleCallback_RoleAssignFails_RollsBackUserAndLoginAndAllowsSigningInAgain()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        // Fail after Identity saved the role row, so the rollback must remove user, login and role
        userManager.AfterAddToRole = () => Task.FromResult(IdentityResult.Failed(new IdentityError { Code = "RoleError" }));

        var failed = await HandleCallbackAsync(sut, database);

        Assert.Equal(ErrorMessages.ExternalAuth.ProviderError, failed.Error);
        Assert.Equal(ErrorType.Validation, failed.ErrorType);
        await AssertNothingCreatedAsync(database);

        userManager.AfterAddToRole = null;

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
    public async Task HandleCallback_RoleAssignThrows_RollsBackUserAndLoginAndAllowsSigningInAgain()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        userManager.AfterAddToRole = () => throw new InvalidOperationException("simulated role failure");

        await Assert.ThrowsAsync<InvalidOperationException>(() => HandleCallbackAsync(sut, database));
        await AssertNothingCreatedAsync(database);

        userManager.AfterAddToRole = null;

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
        userManager.AfterAddToRole = () => ++attempts == 1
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

    /// <summary>
    /// Runs an anonymous callback with its own fresh state, because each callback consumes the state it is given.
    /// </summary>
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
            context);
    }

    /// <summary>
    /// Asserts on a fresh context that no user, external login or role assignment was left behind, and that
    /// nobody was signed in.
    /// </summary>
    private async Task AssertNothingCreatedAsync(IdentityPostgresDatabase database)
    {
        await using var verify = database.CreateContext();
        Assert.Empty(await verify.Users.ToListAsync());
        Assert.Empty(await verify.UserLogins.ToListAsync());
        Assert.Empty(await verify.UserRoles.ToListAsync());
        await AssertSideEffectCountAsync(0);
    }

    /// <summary>
    /// Asserts on a fresh context that exactly one user exists with the external login and the default role, and
    /// that it was signed in and audited exactly once.
    /// </summary>
    private async Task AssertCreatedOnceAsync(
        IdentityPostgresDatabase database, Result<ExternalCallbackOutput> result)
    {
        Assert.True(result.IsSuccess);
        Assert.True(result.Value.IsNewUser);

        await using var verify = database.CreateContext();
        var user = Assert.Single(await verify.Users.ToListAsync());
        var login = Assert.Single(await verify.UserLogins.ToListAsync());
        Assert.Equal((user.Id, Provider, ProviderKey), (login.UserId, login.LoginProvider, login.ProviderKey));
        var userRole = Assert.Single(await verify.UserRoles.ToListAsync());
        Assert.Equal((user.Id, database.UserRoleId), (userRole.UserId, userRole.RoleId));
        await _tokenSessionService.Received(1).GenerateTokensAsync(
            Arg.Is<ApplicationUser>(u => u.Id == user.Id), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await AssertSideEffectCountAsync(1);
    }

    private async Task AssertSideEffectCountAsync(int count)
    {
        await _tokenSessionService.Received(count).GenerateTokensAsync(
            Arg.Any<ApplicationUser>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await _auditService.Received(count).LogAsync(
            AuditActions.ExternalAccountCreated,
            userId: Arg.Any<Guid?>(),
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());
    }
}
