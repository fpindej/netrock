using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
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
using MyProject.Infrastructure.Telemetry;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Login and 2FA completion lockout through the real Identity <see cref="UserManager{TUser}"/> and <see cref="SignInManager{TUser}"/>,
/// so the tests pin Identity's own lockout order instead of a mocked sign-in result: a locked account answers
/// like a wrong password, never verifies the real password, never grows the failed-access count, and the
/// owner is emailed once, when the lock begins. The metrics are asserted on the same real paths: the attempt that starts
/// a lockout records one lockout, and attempts against an account that is already locked record none.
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

    // Frozen copies of the metric contract: dashboards and alerts query these literals
    private readonly TestMeterFactory _meterFactory = new();
    private readonly MetricCollector<long> _loginFailures;
    private readonly MetricCollector<long> _twoFactorFailures;
    private readonly MetricCollector<long> _lockouts;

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
        _userManager.RegisterTokenProvider(TokenOptions.DefaultAuthenticatorProvider,
            new AuthenticatorTokenProvider<ApplicationUser>());

        _loginFailures = new MetricCollector<long>(_meterFactory, "MyProject", "myproject.auth.login.failures");
        _twoFactorFailures = new MetricCollector<long>(_meterFactory, "MyProject", "myproject.auth.two_factor.failures");
        _lockouts = new MetricCollector<long>(_meterFactory, "MyProject", "myproject.auth.lockouts");
        var metrics = new AuthenticationMetrics(_meterFactory);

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
        tokenProvider.GenerateAccessToken(Arg.Any<ApplicationUser>(), Arg.Any<Guid?>(), Arg.Any<AccessTokenWindow>()).Returns("access-token");
        tokenProvider.GenerateRefreshToken().Returns("refresh-token");
        var tokenSessionService = new TokenSessionService(
            tokenProvider, TimeProvider.System, Substitute.For<ICookieService>(),
            Substitute.For<HybridCache>(), authOptions, _dbContext,
            Substitute.For<ILogger<TokenSessionService>>(), metrics);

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
            _dbContext,
            metrics);
    }

    public void Dispose()
    {
        _userManager.Dispose();
        _dbContext.Dispose();
        _loginFailures.Dispose();
        _twoFactorFailures.Dispose();
        _lockouts.Dispose();
        _meterFactory.Dispose();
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
        Assert.Equal(Enumerable.Repeat("wrong_password", MaxFailedAttempts), Reasons(_loginFailures));
        Assert.Equal(["password"], Methods(_lockouts));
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
        _loginFailures.Clear();
        _lockouts.Clear();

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

        // Attempts against a locked account are failures of their own kind and start no further lockout
        Assert.Equal(["account_locked", "account_locked"], Reasons(_loginFailures));
        Assert.Empty(_lockouts.GetMeasurementSnapshot());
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
        Assert.Equal(["account_locked"], Reasons(_loginFailures));
        Assert.Empty(_lockouts.GetMeasurementSnapshot());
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
        Assert.Equal([("recovery_code", "account_locked")], MethodsAndReasons(_twoFactorFailures));
        Assert.Empty(_lockouts.GetMeasurementSnapshot());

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
        Assert.Empty(_loginFailures.GetMeasurementSnapshot());
        Assert.Empty(_lockouts.GetMeasurementSnapshot());
    }

    [Fact]
    public async Task Login_UnknownUser_RecordsUnknownUserFailure()
    {
        var result = await _sut.Login("nobody@example.com", Password);

        Assert.Equal(ErrorMessages.Auth.LoginInvalidCredentials, result.Error);
        Assert.Equal(["unknown_user"], Reasons(_loginFailures));
    }

    [Fact]
    public async Task Login_PasswordlessAccount_RecordsNoPasswordFailure()
    {
        var created = await _userManager.CreateAsync(new ApplicationUser { UserName = Email, Email = Email, EmailConfirmed = true });
        Assert.True(created.Succeeded);

        var result = await _sut.Login(Email, Password);

        Assert.Equal(ErrorMessages.Auth.LoginInvalidCredentials, result.Error);
        Assert.Equal(["no_password"], Reasons(_loginFailures));
    }

    [Fact]
    public async Task CompleteTwoFactorLogin_RepeatedWrongCodes_RecordOneAuthenticatorLockoutThenChallengeLocked()
    {
        var user = await CreateUserAsync();
        await _userManager.SetTwoFactorEnabledAsync(user, true);
        var challengeToken = (await _sut.Login(Email, Password)).Value.ChallengeToken!;

        for (var attempt = 1; attempt <= MaxFailedAttempts; attempt++)
        {
            var result = await _sut.CompleteTwoFactorLoginAsync(challengeToken, "000000", false);
            Assert.Equal(ErrorMessages.TwoFactor.InvalidCode, result.Error);
        }

        var exhausted = await _sut.CompleteTwoFactorLoginAsync(challengeToken, "000000", false);

        Assert.Equal(ErrorMessages.TwoFactor.ChallengeLocked, exhausted.Error);
        Assert.True(await _userManager.IsLockedOutAsync(await ReloadUserAsync()));
        Assert.Equal(
            [.. Enumerable.Repeat(("authenticator", "wrong_code"), MaxFailedAttempts), ("authenticator", "challenge_locked")],
            MethodsAndReasons(_twoFactorFailures));
        Assert.Equal(["authenticator"], Methods(_lockouts));
        Assert.Empty(_loginFailures.GetMeasurementSnapshot());
    }

    [Fact]
    public async Task CompleteTwoFactorRecoveryLogin_RepeatedWrongCodes_RecordOneRecoveryCodeLockout()
    {
        var user = await CreateUserAsync();
        await _userManager.SetTwoFactorEnabledAsync(user, true);
        await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 2);
        var challengeToken = (await _sut.Login(Email, Password)).Value.ChallengeToken!;

        for (var attempt = 1; attempt <= MaxFailedAttempts; attempt++)
        {
            var result = await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, "WRONG-CODE", false);
            Assert.Equal(ErrorMessages.TwoFactor.RecoveryCodeInvalid, result.Error);
        }

        Assert.True(await _userManager.IsLockedOutAsync(await ReloadUserAsync()));
        Assert.Equal(Enumerable.Repeat(("recovery_code", "wrong_code"), MaxFailedAttempts), MethodsAndReasons(_twoFactorFailures));
        Assert.Equal(["recovery_code"], Methods(_lockouts));
    }

    [Fact]
    public async Task CompleteTwoFactorLogin_LockedAfterChallenge_RecordsAccountLockedWithoutLockout()
    {
        var user = await CreateUserAsync();
        await _userManager.SetTwoFactorEnabledAsync(user, true);
        var challengeToken = (await _sut.Login(Email, Password)).Value.ChallengeToken!;
        await _userManager.SetLockoutEndDateAsync(user, TimeProvider.System.GetUtcNow().AddYears(100));

        var result = await _sut.CompleteTwoFactorLoginAsync(challengeToken, "000000", false);

        Assert.Equal(ErrorMessages.TwoFactor.InvalidCode, result.Error);
        Assert.Equal([("authenticator", "account_locked")], MethodsAndReasons(_twoFactorFailures));
        Assert.Empty(_lockouts.GetMeasurementSnapshot());
    }

    [Fact]
    public async Task CompleteTwoFactorLogin_UnknownOrUsedChallenge_RecordsChallengeFailures()
    {
        var user = await CreateUserAsync();
        await _userManager.SetTwoFactorEnabledAsync(user, true);
        var codes = (await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 2))!.ToList();
        var challengeToken = (await _sut.Login(Email, Password)).Value.ChallengeToken!;
        Assert.True((await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, codes[0], false)).IsSuccess);

        var unknown = await _sut.CompleteTwoFactorLoginAsync("not-a-challenge", "000000", false);
        var used = await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, codes[1], false);

        Assert.Equal(ErrorMessages.TwoFactor.ChallengeNotFound, unknown.Error);
        Assert.Equal(ErrorMessages.TwoFactor.ChallengeNotFound, used.Error);
        Assert.Equal(
            [("authenticator", "challenge_invalid"), ("recovery_code", "challenge_already_used")],
            MethodsAndReasons(_twoFactorFailures));
    }

    [Fact]
    public async Task FailedSignIns_TagsCarryOnlyFixedKeysAndNoAccountData()
    {
        var user = await CreateUserAsync();
        await _sut.Login("nobody@example.com", Password);
        await TripLockoutAsync();
        await _sut.Login(Email, Password);
        await _userManager.SetLockoutEndDateAsync(user, null);
        await _userManager.SetTwoFactorEnabledAsync(user, true);
        await _userManager.ResetAccessFailedCountAsync(user);
        var challengeToken = (await _sut.Login(Email, Password)).Value.ChallengeToken!;
        await _sut.CompleteTwoFactorLoginAsync(challengeToken, "000000", false);
        await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, "WRONG-CODE", false);

        var tags = new[] { _loginFailures, _twoFactorFailures, _lockouts }
            .SelectMany(collector => collector.GetMeasurementSnapshot())
            .SelectMany(measurement => measurement.Tags)
            .ToList();

        Assert.NotEmpty(tags);
        Assert.All(tags, tag =>
        {
            Assert.Contains(tag.Key, new[] { "reason", "method" });
            var value = Assert.IsType<string>(tag.Value);
            Assert.Matches("^[a-z_]+$", value);
            Assert.DoesNotContain("example", value, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(user.Id.ToString(), value, StringComparison.OrdinalIgnoreCase);
        });
    }

    private static List<string> Reasons(MetricCollector<long> collector) =>
        [.. collector.GetMeasurementSnapshot().Select(m => Assert.IsType<string>(m.Tags["reason"]))];

    private static List<string> Methods(MetricCollector<long> collector) =>
        [.. collector.GetMeasurementSnapshot().Select(m => Assert.IsType<string>(m.Tags["method"]))];

    private static List<(string Method, string Reason)> MethodsAndReasons(MetricCollector<long> collector) =>
        [.. collector.GetMeasurementSnapshot().Select(m =>
            (Assert.IsType<string>(m.Tags["method"]), Assert.IsType<string>(m.Tags["reason"])))];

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
