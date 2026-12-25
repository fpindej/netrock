using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MyProject.Application.Cookies;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Email;
using MyProject.Application.Features.Email.Models;
using MyProject.Application.Identity;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Email.Options;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Login and 2FA completion lockout through the real Identity <see cref="UserManager{TUser}"/> and <see cref="SignInManager{TUser}"/>,
/// so the tests pin Identity's own lockout order instead of a mocked sign-in result: a locked account answers
/// like a wrong password, never verifies the real password, never grows the failed-access count, and the
/// owner is emailed once, when the lock begins.
/// </summary>
public class AuthenticationServiceLockoutTests : IDisposable
{
    private const string Email = "owner@example.com";
    private const string Password = "Correct-Password1";
    private const int MaxFailedAttempts = 5;

    private readonly MyProjectDbContext _dbContext = TestDbContextFactory.Create();
    private readonly CountingPasswordHasher _passwordHasher = new();
    private readonly ITemplatedEmailSender _emailSender = Substitute.For<ITemplatedEmailSender>();
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly AuthenticationService _sut;

    public AuthenticationServiceLockoutTests()
    {
        var identityOptions = Options.Create(new IdentityOptions
        {
            Lockout =
            {
                MaxFailedAccessAttempts = MaxFailedAttempts,
                DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5),
                AllowedForNewUsers = true
            }
        });

        _userManager = new UserManager<ApplicationUser>(
            new UserStore<ApplicationUser, ApplicationRole, MyProjectDbContext, Guid>(_dbContext),
            identityOptions, _passwordHasher, [], [], new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(), Substitute.For<IServiceProvider>(),
            NullLogger<UserManager<ApplicationUser>>.Instance);

        var signInManager = new SignInManager<ApplicationUser>(
            _userManager, Substitute.For<IHttpContextAccessor>(),
            Substitute.For<IUserClaimsPrincipalFactory<ApplicationUser>>(), identityOptions,
            NullLogger<SignInManager<ApplicationUser>>.Instance, Substitute.For<Microsoft.AspNetCore.Authentication.IAuthenticationSchemeProvider>(),
            Substitute.For<IUserConfirmation<ApplicationUser>>());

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

        var tokenProvider = Substitute.For<ITokenProvider>();
        tokenProvider.GenerateAccessToken(Arg.Any<ApplicationUser>()).Returns("access-token");
        tokenProvider.GenerateRefreshToken().Returns("refresh-token");
        var tokenSessionService = new TokenSessionService(
            tokenProvider, TimeProvider.System, Substitute.For<ICookieService>(),
            Substitute.For<HybridCache>(), authOptions, _dbContext,
            Substitute.For<ILogger<TokenSessionService>>());

        _sut = new AuthenticationService(
            _userManager,
            signInManager,
            TimeProvider.System,
            Substitute.For<IUserContext>(),
            _emailSender,
            new EmailTokenService(_dbContext, TimeProvider.System, authOptions),
            Substitute.For<IAuditService>(),
            tokenSessionService,
            authOptions,
            emailOptions,
            Substitute.For<ILogger<AuthenticationService>>(),
            _dbContext);
    }

    public void Dispose()
    {
        _userManager.Dispose();
        _dbContext.Dispose();
    }

    [Fact]
    public async Task Login_RepeatedWrongPasswords_TripLockoutOnceAndEmailOnce()
    {
        await CreateUserAsync();

        for (var attempt = 1; attempt <= MaxFailedAttempts; attempt++)
        {
            var result = await _sut.Login(Email, "wrong-password");
            Assert.Equal(ErrorMessages.Auth.LoginInvalidCredentials, result.Error);
        }

        var user = await ReloadUserAsync();
        Assert.True(await _userManager.IsLockedOutAsync(user));
        await _emailSender.Received(1).SendSafeAsync(
            EmailTemplateNames.AccountLocked,
            Arg.Is<AccountLockedModel>(m => m.LockoutDuration == "5 minutes"),
            Email,
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("wrong-password")]
    [InlineData(Password)]
    public async Task Login_WhileLockedOut_ReturnsInvalidCredentialsAndChangesNothing(string password)
    {
        await CreateUserAsync();
        await TripLockoutAsync();
        var lockedUser = await ReloadUserAsync();
        var lockoutEnd = lockedUser.LockoutEnd;
        var failedCount = lockedUser.AccessFailedCount;
        var verificationsBefore = _passwordHasher.VerifiedHashes.Count;
        _emailSender.ClearReceivedCalls();

        var first = await _sut.Login(Email, password);
        var second = await _sut.Login(Email, password);

        Assert.Equal(ErrorMessages.Auth.LoginInvalidCredentials, first.Error);
        Assert.Equal(ErrorType.Unauthorized, first.ErrorType);
        Assert.Equal(ErrorMessages.Auth.LoginInvalidCredentials, second.Error);

        // Each attempt burns exactly one hash, and never against the user's real one
        var burned = _passwordHasher.VerifiedHashes.Skip(verificationsBefore).ToList();
        Assert.Equal(2, burned.Count);
        Assert.All(burned, hash => Assert.NotEqual(lockedUser.PasswordHash, hash));

        var user = await ReloadUserAsync();
        Assert.Equal(failedCount, user.AccessFailedCount);
        Assert.Equal(lockoutEnd, user.LockoutEnd);
        await _emailSender.DidNotReceive().SendSafeAsync(
            Arg.Any<string>(), Arg.Any<AccountLockedModel>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Empty(_dbContext.RefreshTokens);
    }

    [Fact]
    public async Task Login_AdminLocked_CorrectPassword_ReturnsInvalidCredentialsWithoutEmail()
    {
        var user = await CreateUserAsync();
        await _userManager.SetLockoutEndDateAsync(user, TimeProvider.System.GetUtcNow().AddYears(100));

        var result = await _sut.Login(Email, Password);

        Assert.Equal(ErrorMessages.Auth.LoginInvalidCredentials, result.Error);
        Assert.Equal(0, (await ReloadUserAsync()).AccessFailedCount);
        await _emailSender.DidNotReceive().SendSafeAsync(
            Arg.Any<string>(), Arg.Any<AccountLockedModel>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Login_LockedOut_TwoFactorEnabled_CorrectPassword_IssuesNoChallenge()
    {
        var user = await CreateUserAsync();
        await _userManager.SetTwoFactorEnabledAsync(user, true);
        await TripLockoutAsync();

        var result = await _sut.Login(Email, Password);

        Assert.Equal(ErrorMessages.Auth.LoginInvalidCredentials, result.Error);
        Assert.Empty(_dbContext.TwoFactorChallenges);
    }

    [Fact]
    public async Task CompleteTwoFactorRecoveryLogin_AdminLockedAfterChallenge_KeepsRecoveryCodeUntilUnlocked()
    {
        var user = await CreateUserAsync();
        await _userManager.SetTwoFactorEnabledAsync(user, true);
        var codes = (await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 2))!.ToList();
        var login = await _sut.Login(Email, Password);
        var challengeToken = login.Value.ChallengeToken!;
        await _userManager.SetLockoutEndDateAsync(user, TimeProvider.System.GetUtcNow().AddYears(100));

        var locked = await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, codes[0], false);

        Assert.Equal(ErrorMessages.TwoFactor.RecoveryCodeInvalid, locked.Error);
        Assert.Equal(ErrorType.Unauthorized, locked.ErrorType);
        Assert.Equal(2, await _userManager.CountRecoveryCodesAsync(await ReloadUserAsync()));
        Assert.Empty(_dbContext.RefreshTokens);

        // The same code and challenge work once unlocked, so only the lock rejected them
        await _userManager.SetLockoutEndDateAsync(user, null);
        var unlocked = await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, codes[0], false);

        Assert.True(unlocked.IsSuccess);
        Assert.Equal(1, await _userManager.CountRecoveryCodesAsync(await ReloadUserAsync()));
    }

    [Fact]
    public async Task Login_NotLockedOut_CorrectPassword_Succeeds()
    {
        await CreateUserAsync();

        var result = await _sut.Login(Email, Password);

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Value.Tokens);
    }

    private async Task<ApplicationUser> CreateUserAsync()
    {
        var user = new ApplicationUser { UserName = Email, Email = Email, EmailConfirmed = true };
        var created = await _userManager.CreateAsync(user, Password);
        Assert.True(created.Succeeded);
        return user;
    }

    private async Task TripLockoutAsync()
    {
        for (var attempt = 1; attempt <= MaxFailedAttempts; attempt++)
        {
            await _sut.Login(Email, "wrong-password");
        }

        Assert.True(await _userManager.IsLockedOutAsync(await ReloadUserAsync()));
    }

    private async Task<ApplicationUser> ReloadUserAsync()
    {
        var user = await _userManager.FindByNameAsync(Email);
        Assert.NotNull(user);
        return user;
    }
}
