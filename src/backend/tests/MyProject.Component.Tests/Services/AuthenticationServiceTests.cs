using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using MyProject.Application.Caching.Constants;
using MyProject.Application.Cookies;
using MyProject.Application.Cookies.Constants;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Application.Features.Email;
using MyProject.Application.Features.Email.Models;
using MyProject.Application.Identity;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Email.Options;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Telemetry;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

public class AuthenticationServiceTests : IDisposable
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SignInManager<ApplicationUser> _signInManager;
    private readonly ITokenProvider _tokenProvider;
    private readonly FakeTimeProvider _timeProvider;
    private readonly ICookieService _cookieService;
    private readonly IUserContext _userContext;
    private readonly HybridCache _hybridCache;
    private readonly ITemplatedEmailSender _templatedEmailSender;
    private readonly IAuditService _auditService;
    private readonly MyProjectDbContext _dbContext;
    private readonly ITokenSessionService _tokenSessionService;
    private readonly FailNextEmailTokenSaveInterceptor _emailTokenSaveFailure = new();
    private readonly CountingPasswordHasher _passwordHasher = new();
    private readonly TestMeterFactory _meterFactory = new();
    private readonly MetricCollector<long> _twoFactorFailures;
    private readonly AuthenticationService _sut;

    public AuthenticationServiceTests()
    {
        _userManager = IdentityMockHelpers.CreateMockUserManager(_passwordHasher);
        _signInManager = IdentityMockHelpers.CreateMockSignInManager(_userManager);
        _tokenProvider = Substitute.For<ITokenProvider>();
        _timeProvider = new FakeTimeProvider(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
        _cookieService = Substitute.For<ICookieService>();
        _userContext = Substitute.For<IUserContext>();
        _hybridCache = Substitute.For<HybridCache>();
        _templatedEmailSender = Substitute.For<ITemplatedEmailSender>();
        _dbContext = TestDbContextFactory.Create(interceptors: _emailTokenSaveFailure);

        var authOptions = Options.Create(new AuthenticationOptions
        {
            Jwt = new AuthenticationOptions.JwtOptions
            {
                Key = "ThisIsATestSigningKeyThatIsAtLeast64CharactersLongForTestFixtures!",
                Issuer = "test-issuer",
                Audience = "test-audience",
                AccessTokenLifetime = TimeSpan.FromMinutes(10),
                RefreshToken = new AuthenticationOptions.JwtOptions.RefreshTokenOptions
                {
                    PersistentLifetime = TimeSpan.FromDays(7),
                    SessionLifetime = TimeSpan.FromHours(24)
                }
            }
        });

        var emailOptions = Options.Create(new EmailOptions
        {
            FromAddress = "noreply@test.com",
            FromName = "Test",
            FrontendBaseUrl = "https://test.example.com"
        });

        var emailTokenService = new EmailTokenService(_dbContext, _timeProvider, authOptions);
        _auditService = Substitute.For<IAuditService>();

        var metrics = new AuthenticationMetrics(_meterFactory);
        _twoFactorFailures = new MetricCollector<long>(_meterFactory, "MyProject", "myproject.auth.two_factor.failures");

        _tokenSessionService = new TokenSessionService(
            _tokenProvider, _timeProvider, _cookieService, _hybridCache,
            authOptions, _dbContext, Substitute.For<ILogger<TokenSessionService>>(), metrics);

        _sut = new AuthenticationService(
            _userManager,
            _signInManager,
            _timeProvider,
            _userContext,
            _templatedEmailSender,
            emailTokenService,
            _auditService,
            _tokenSessionService,
            authOptions,
            emailOptions,
            Substitute.For<ILogger<AuthenticationService>>(),
            _dbContext,
            metrics);
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _userManager.Dispose();
        _twoFactorFailures.Dispose();
        _meterFactory.Dispose();
    }

    /// <summary>Asserts that exactly one two-factor failure was recorded, with the given method and reason tag values.</summary>
    private void AssertSingleTwoFactorFailure(string method, string reason)
    {
        var measurement = Assert.Single(_twoFactorFailures.GetMeasurementSnapshot());
        Assert.Equal(2, measurement.Tags.Count);
        Assert.Equal(method, measurement.Tags["method"]);
        Assert.Equal(reason, measurement.Tags["reason"]);
    }

    private ApplicationUser CreateTestUser(Guid? id = null, string? userName = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        UserName = userName ?? "test@example.com",
        // Password-based accounts carry a hash; passwordless (external-only) users are created explicitly
        PasswordHash = "hashed-password",
        SecurityStamp = "security-stamp"
    };

    /// <summary>Stores the user, because issuing a session compares the stored security stamp.</summary>
    private void StoreUser(ApplicationUser user)
    {
        _dbContext.Users.Add(user);
        _dbContext.SaveChanges();
    }

    private void SetupSuccessfulLogin(ApplicationUser user, string password = "password123")
    {
        StoreUser(user);
        _userManager.FindByNameAsync(user.UserName!).Returns(user);
        _signInManager.CheckPasswordSignInAsync(user, password, true)
            .Returns(SignInResult.Success);
        _tokenProvider.GenerateAccessToken(user, Arg.Any<Guid>(), Arg.Any<AccessTokenWindow>()).Returns("access-token");
        _tokenProvider.GenerateRefreshToken().Returns("refresh-token");
    }

    private async Task<string> SeedTwoFactorChallengeAsync(
        Guid userId,
        bool isUsed = false,
        bool isExpired = false,
        bool isRememberMe = false,
        int failedAttempts = 0)
    {
        var plainToken = "test-challenge-" + Guid.NewGuid().ToString("N");
        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;

        _dbContext.TwoFactorChallenges.Add(new TwoFactorChallenge
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256(plainToken),
            UserId = userId,
            CreatedAt = utcNow.AddMinutes(-1),
            ExpiresAt = isExpired ? utcNow.AddMinutes(-1) : utcNow.AddMinutes(5),
            IsUsed = isUsed,
            IsRememberMe = isRememberMe,
            FailedAttempts = failedAttempts
        });
        await _dbContext.SaveChangesAsync();
        return plainToken;
    }

    #region Request aborted before the audit event

    [Theory]
    [InlineData("unknown")]
    [InlineData("passwordless")]
    [InlineData("locked")]
    [InlineData("lockout_triggered")]
    [InlineData("wrong_password")]
    public async Task Login_FailsAfterClientDisconnects_Audits(string scenario)
    {
        var user = CreateTestUser();
        if (scenario != "unknown")
        {
            _userManager.FindByNameAsync(user.UserName!).Returns(user);
        }

        if (scenario == "passwordless")
        {
            user.PasswordHash = null;
        }

        _userManager.IsLockedOutAsync(user).Returns(scenario == "locked");
        _signInManager.CheckPasswordSignInAsync(user, "wrong-password", true)
            .Returns(scenario == "lockout_triggered" ? SignInResult.LockedOut : SignInResult.Failed);
        using var request = new CancellationTokenSource();
        await request.CancelAsync();

        var result = await _sut.Login(user.UserName!, "wrong-password", cancellationToken: request.Token);

        Assert.Equal(ErrorMessages.Auth.LoginInvalidCredentials, result.Error);
        await AssertAuditedWithoutTheRequestToken(AuditActions.LoginFailure, scenario == "unknown" ? null : user.Id);
    }

    [Fact]
    public async Task Login_ClientDisconnectsAfterPasswordCheck_SignsInAndAudits()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);
        using var request = new CancellationTokenSource();
        _tokenProvider.GenerateAccessToken(user, Arg.Any<Guid>(), Arg.Any<AccessTokenWindow>()).Returns(_ => AbortThen(request, "access-token"));

        var result = await _sut.Login(user.UserName!, "password123", cancellationToken: request.Token);

        Assert.True(result.IsSuccess);
        await AssertAuditedWithoutTheRequestToken(AuditActions.LoginSuccess, user.Id);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TwoFactorLogin_ClientDisconnectsDuringFailedAttempt_CountsAndAudits(bool recovery, bool locked)
    {
        var user = SetupTwoFactorUser();
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id);
        using var request = new CancellationTokenSource();
        _userManager.IsLockedOutAsync(user).Returns(_ => AbortThen(request, locked));
        _userManager.VerifyTwoFactorTokenAsync(user, Arg.Any<string>(), "000000").Returns(false);
        _userManager.RedeemTwoFactorRecoveryCodeAsync(user, "000000").Returns(IdentityResult.Failed());

        var result = recovery
            ? await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, "000000", false, request.Token)
            : await _sut.CompleteTwoFactorLoginAsync(challengeToken, "000000", false, request.Token);

        Assert.True(result.IsFailure);
        Assert.Equal(1, (await _dbContext.TwoFactorChallenges.AsNoTracking().SingleAsync()).FailedAttempts);
        await AssertAuditedWithoutTheRequestToken(AuditActions.TwoFactorLoginFailure, user.Id);
    }

    [Fact]
    public async Task TwoFactorLogin_LockedChallenge_AuditsWithoutTheRequestToken()
    {
        var user = SetupTwoFactorUser();
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id, failedAttempts: 100);
        using var request = new CancellationTokenSource();

        var result = await _sut.CompleteTwoFactorLoginAsync(challengeToken, "123456", false, request.Token);

        Assert.Equal(ErrorMessages.TwoFactor.ChallengeLocked, result.Error);
        await AssertAuditedWithoutTheRequestToken(AuditActions.TwoFactorLoginFailure, user.Id);
    }

    [Fact]
    public async Task TwoFactorLogin_ClientDisconnectsAfterCodeCheck_SignsInAndAudits()
    {
        var user = SetupTwoFactorUser();
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id);
        using var request = new CancellationTokenSource();
        _userManager.VerifyTwoFactorTokenAsync(user, Arg.Any<string>(), "123456")
            .Returns(_ => AbortThen(request, true));

        var result = await _sut.CompleteTwoFactorLoginAsync(challengeToken, "123456", false, request.Token);

        Assert.True(result.IsSuccess);
        Assert.True((await _dbContext.TwoFactorChallenges.AsNoTracking().SingleAsync()).IsUsed);
        await AssertAuditedWithoutTheRequestToken(AuditActions.TwoFactorLoginSuccess, user.Id);
    }

    [Fact]
    public async Task TwoFactorRecoveryLogin_ClientDisconnectsAfterRedeem_SignsInAndAudits()
    {
        var user = SetupTwoFactorUser();
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id);
        using var request = new CancellationTokenSource();
        _userManager.RedeemTwoFactorRecoveryCodeAsync(user, "recovery-code")
            .Returns(_ => AbortThen(request, IdentityResult.Success));

        var result = await _sut.CompleteTwoFactorRecoveryLoginAsync(
            challengeToken, "recovery-code", false, request.Token);

        Assert.True(result.IsSuccess);
        await AssertAuditedWithoutTheRequestToken(AuditActions.TwoFactorRecoveryCodeUsed, user.Id);
        await AssertAuditedWithoutTheRequestToken(AuditActions.TwoFactorLoginSuccess, user.Id);
    }

    [Fact]
    public async Task TwoFactorRecoveryLogin_TokenGenerationThrows_StillAuditsTheSpentCode()
    {
        var user = SetupTwoFactorUser();
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id);
        _userManager.RedeemTwoFactorRecoveryCodeAsync(user, "recovery-code").Returns(IdentityResult.Success);
        _tokenProvider.GenerateAccessToken(user, Arg.Any<Guid>(), Arg.Any<AccessTokenWindow>())
            .Returns<string>(_ => throw new InvalidOperationException("simulated token failure"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, "recovery-code", false));

        await AssertAuditedWithoutTheRequestToken(AuditActions.TwoFactorRecoveryCodeUsed, user.Id);
    }

    [Fact]
    public async Task Register_VerificationEmailThrows_StillAudits()
    {
        _userManager.CreateAsync(Arg.Any<ApplicationUser>(), "Password1!").Returns(IdentityResult.Success);
        _userManager.GenerateEmailConfirmationTokenAsync(Arg.Any<ApplicationUser>())
            .Returns<string>(_ => throw new InvalidOperationException("simulated token failure"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _sut.Register(new RegisterInput("test@example.com", "Password1!", null, null, null)));

        await _auditService.Received(1).LogAsync(AuditActions.Register, Arg.Any<Guid?>(), Arg.Any<string?>(),
            Arg.Any<Guid?>(), Arg.Any<string?>(), CancellationToken.None);
    }

    [Fact]
    public async Task ForgotPassword_SendingIsInterrupted_StillAudits()
    {
        var user = CreateTestUser();
        _userManager.FindByEmailAsync("test@example.com").Returns(user);
        _userManager.GeneratePasswordResetTokenAsync(user).Returns("reset-token");
        _templatedEmailSender.SendSafeAsync(Arg.Any<string>(), Arg.Any<ResetPasswordModel>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>()).Returns(_ => throw new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(() => ForgotPasswordAsync("test@example.com"));

        await AssertAuditedWithoutTheRequestToken(AuditActions.PasswordResetRequest, user.Id);
    }

    [Fact]
    public async Task ForgotPassword_TokenSaved_SendsWithoutTheRequestToken()
    {
        var user = CreateTestUser();
        _userManager.FindByEmailAsync("test@example.com").Returns(user);
        _userManager.GeneratePasswordResetTokenAsync(user).Returns("reset-token");
        using var request = new CancellationTokenSource();

        await ForgotPasswordAsync("test@example.com", request.Token);

        await _templatedEmailSender.Received(1).SendSafeAsync(EmailTemplateNames.ResetPassword,
            Arg.Any<ResetPasswordModel>(), "test@example.com", CancellationToken.None);
    }

    [Fact]
    public async Task VerifyEmail_TokenSaveFails_StillAudits()
    {
        var user = CreateTestUser();
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        var rawToken = await SeedEmailTokenAsync(user.Id, "confirm-token", EmailTokenPurpose.EmailVerification);
        _userManager.ConfirmEmailAsync(user, "confirm-token").Returns(IdentityResult.Success);
        _emailTokenSaveFailure.Armed = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _sut.VerifyEmailAsync(new VerifyEmailInput(rawToken)));

        await AssertAuditedWithoutTheRequestToken(AuditActions.EmailVerification, user.Id);
    }

    [Fact]
    public async Task VerifyEmail_ClientDisconnectsAfterConfirming_AuditsAndConsumesTheToken()
    {
        var user = CreateTestUser();
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        var rawToken = await SeedEmailTokenAsync(user.Id, "confirm-token", EmailTokenPurpose.EmailVerification);
        using var request = new CancellationTokenSource();
        _userManager.ConfirmEmailAsync(user, "confirm-token")
            .Returns(_ => AbortThen(request, IdentityResult.Success));

        var result = await _sut.VerifyEmailAsync(new VerifyEmailInput(rawToken), request.Token);

        Assert.True(result.IsSuccess);
        Assert.True((await _dbContext.EmailTokens.AsNoTracking().SingleAsync()).IsUsed);
        await AssertAuditedWithoutTheRequestToken(AuditActions.EmailVerification, user.Id);
    }

    [Fact]
    public async Task ResendVerification_SendingIsInterrupted_StillAudits()
    {
        var user = CreateTestUser();
        user.Email = user.UserName;
        _userContext.UserId.Returns(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.GenerateEmailConfirmationTokenAsync(user).Returns("confirm-token");
        _templatedEmailSender.SendSafeAsync(Arg.Any<string>(), Arg.Any<VerifyEmailModel>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>()).Returns(_ => throw new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(() => _sut.ResendVerificationEmailAsync());

        await AssertAuditedWithoutTheRequestToken(AuditActions.ResendVerificationEmail, user.Id);
    }

    [Theory]
    [InlineData(AuditActions.Logout)]
    [InlineData(AuditActions.PasswordChange)]
    [InlineData(AuditActions.PasswordReset)]
    public async Task SessionRevokingAction_AuditsWithoutTheRequestToken(string action)
    {
        var user = CreateTestUser();
        _userContext.UserId.Returns(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.CheckPasswordAsync(user, "OldPass1!").Returns(true);
        _userManager.ChangePasswordAsync(user, "OldPass1!", "NewPass1!").Returns(IdentityResult.Success);
        _userManager.ResetPasswordAsync(user, "reset-token", "NewPass1!").Returns(IdentityResult.Success);
        var rawToken = await SeedEmailTokenAsync(user.Id, "reset-token", EmailTokenPurpose.PasswordReset);
        using var request = new CancellationTokenSource();

        await (action switch
        {
            AuditActions.Logout => _sut.Logout(cancellationToken: request.Token),
            AuditActions.PasswordChange =>
                _sut.ChangePasswordAsync(new ChangePasswordInput("OldPass1!", "NewPass1!"), request.Token),
            _ => _sut.ResetPasswordAsync(new ResetPasswordInput(rawToken, "NewPass1!"), request.Token)
        });

        await AssertAuditedWithoutTheRequestToken(action, user.Id);
    }

    [Fact]
    public async Task ResendVerification_ClientDisconnects_SendsAndAudits()
    {
        var user = CreateTestUser();
        user.Email = user.UserName;
        _userContext.UserId.Returns(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        using var request = new CancellationTokenSource();
        _userManager.GenerateEmailConfirmationTokenAsync(user).Returns(_ => AbortThen(request, "confirm-token"));

        var result = await _sut.ResendVerificationEmailAsync(request.Token);

        Assert.True(result.IsSuccess);
        await _templatedEmailSender.Received(1).SendSafeAsync(EmailTemplateNames.VerifyEmail,
            Arg.Any<VerifyEmailModel>(), "test@example.com", CancellationToken.None);
        await AssertAuditedWithoutTheRequestToken(AuditActions.ResendVerificationEmail, user.Id);
    }

    private ApplicationUser SetupTwoFactorUser()
    {
        var user = CreateTestUser();
        user.TwoFactorEnabled = true;
        StoreUser(user);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _tokenProvider.GenerateAccessToken(user, Arg.Any<Guid>(), Arg.Any<AccessTokenWindow>()).Returns("access-token");
        _tokenProvider.GenerateRefreshToken().Returns("refresh-token");
        return user;
    }

    /// <summary>Aborts the request while a step completes, so every later step sees a cancelled token.</summary>
    private static T AbortThen<T>(CancellationTokenSource request, T result)
    {
        request.Cancel();
        return result;
    }

    private Task AssertAuditedWithoutTheRequestToken(string action, Guid? userId) =>
        _auditService.Received(1).LogAsync(action, userId, Arg.Any<string?>(), Arg.Any<Guid?>(),
            Arg.Any<string?>(), CancellationToken.None);

    #endregion

    #region Login

    [Fact]
    public async Task Login_ValidCredentials_ReturnsSuccessWithTokens()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);

        var result = await _sut.Login("test@example.com", "password123");

        Assert.True(result.IsSuccess);
        Assert.False(result.Value.RequiresTwoFactor);
        Assert.NotNull(result.Value.Tokens);
        Assert.Equal("access-token", result.Value.Tokens.AccessToken);
        Assert.Equal("refresh-token", result.Value.Tokens.RefreshToken);
        await _auditService.Received(1).LogAsync(
            AuditActions.LoginSuccess,
            userId: user.Id,
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Login_ValidCredentials_StoresRefreshTokenInDatabase()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);

        await _sut.Login("test@example.com", "password123");

        var storedToken = Assert.Single(_dbContext.RefreshTokens);
        Assert.Equal(HashHelper.Sha256("refresh-token"), storedToken.Token);
        Assert.Equal(user.Id, storedToken.UserId);
        Assert.False(storedToken.IsUsed);
        Assert.False(storedToken.IsInvalidated);
    }

    [Fact]
    public async Task Login_ValidCredentials_SetsCreatedAtToCurrentTime()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);

        await _sut.Login("test@example.com", "password123");

        var storedToken = Assert.Single(_dbContext.RefreshTokens);
        Assert.Equal(_timeProvider.GetUtcNow().UtcDateTime, storedToken.CreatedAt);
    }

    [Fact]
    public async Task Login_WithRememberMe_UsesPersistentLifetime()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);

        await _sut.Login("test@example.com", "password123", rememberMe: true);

        var storedToken = Assert.Single(_dbContext.RefreshTokens);
        var expectedExpiry = _timeProvider.GetUtcNow().UtcDateTime.AddDays(7);
        Assert.Equal(expectedExpiry, storedToken.ExpiredAt);
    }

    [Fact]
    public async Task Login_WithoutRememberMe_UsesSessionLifetime()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);

        await _sut.Login("test@example.com", "password123", rememberMe: false);

        var storedToken = Assert.Single(_dbContext.RefreshTokens);
        var expectedExpiry = _timeProvider.GetUtcNow().UtcDateTime.AddHours(24);
        Assert.Equal(expectedExpiry, storedToken.ExpiredAt);
    }

    [Fact]
    public async Task Login_InvalidUser_ReturnsUnauthorized()
    {
        _userManager.FindByNameAsync("unknown@example.com").Returns((ApplicationUser?)null);

        var result = await _sut.Login("unknown@example.com", "password123");

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.LoginInvalidCredentials, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task Login_InvalidUser_MasksAttemptedEmailInAuditMetadata()
    {
        _userManager.FindByNameAsync("unknown@example.com").Returns((ApplicationUser?)null);

        await _sut.Login("unknown@example.com", "password123");

        await _auditService.Received(1).LogAsync(
            AuditActions.LoginFailure,
            userId: Arg.Any<Guid?>(),
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Is<string?>(m =>
                m != null && m.Contains("u***@e***.com") && !m.Contains("unknown@example.com")),
            ct: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Login_ExternalOnlyAccount_ReturnsSameGenericFailure()
    {
        // Passwordless (OAuth-only) accounts must be indistinguishable from unknown accounts
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = "external@example.com",
            PasswordHash = null
        };
        _userManager.FindByNameAsync("external@example.com").Returns(user);

        var result = await _sut.Login("external@example.com", "password123");

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.LoginInvalidCredentials, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
        // The password sign-in pipeline is never entered for passwordless accounts
        await _signInManager.DidNotReceive().CheckPasswordSignInAsync(
            Arg.Any<ApplicationUser>(), Arg.Any<string>(), Arg.Any<bool>());
        await _auditService.Received(1).LogAsync(
            AuditActions.LoginFailure,
            userId: user.Id,
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Login_WrongPassword_ReturnsUnauthorized()
    {
        var user = CreateTestUser();
        _userManager.FindByNameAsync("test@example.com").Returns(user);
        _signInManager.CheckPasswordSignInAsync(user, "wrong", true)
            .Returns(SignInResult.Failed);

        var result = await _sut.Login("test@example.com", "wrong");

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.LoginInvalidCredentials, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
        await _auditService.Received(1).LogAsync(
            AuditActions.LoginFailure,
            userId: user.Id,
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());
        await _templatedEmailSender.DidNotReceive().SendSafeAsync(
            EmailTemplateNames.AccountLocked, Arg.Any<AccountLockedModel>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("wrong-password")]
    [InlineData("password123")]
    public async Task Login_AlreadyLockedOut_ReturnsInvalidCredentialsWithoutCheckingPassword(string password)
    {
        var user = CreateTestUser();
        user.Email = user.UserName;
        _userManager.FindByNameAsync(user.UserName!).Returns(user);
        _userManager.IsLockedOutAsync(user).Returns(true);

        var result = await _sut.Login(user.UserName!, password);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.LoginInvalidCredentials, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
        // A dummy hash is burned for timing parity, never the user's real one
        var verifiedHash = Assert.Single(_passwordHasher.VerifiedHashes);
        Assert.NotEqual(user.PasswordHash, verifiedHash);
        await _signInManager.DidNotReceive().CheckPasswordSignInAsync(
            Arg.Any<ApplicationUser>(), Arg.Any<string>(), Arg.Any<bool>());
        await _userManager.DidNotReceive().AccessFailedAsync(Arg.Any<ApplicationUser>());
        await _templatedEmailSender.DidNotReceive().SendSafeAsync(
            Arg.Any<string>(), Arg.Any<AccountLockedModel>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _auditService.Received(1).LogAsync(
            AuditActions.LoginFailure,
            userId: user.Id,
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Is<string?>(m => m != null && m.Contains("account_locked")),
            ct: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Login_AlreadyLockedOut_TwoFactorEnabled_IssuesNoChallenge()
    {
        var user = CreateTestUser();
        user.TwoFactorEnabled = true;
        _userManager.FindByNameAsync(user.UserName!).Returns(user);
        _userManager.IsLockedOutAsync(user).Returns(true);

        var result = await _sut.Login(user.UserName!, "password123");

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.LoginInvalidCredentials, result.Error);
        Assert.Empty(_dbContext.TwoFactorChallenges);
    }

    [Fact]
    public async Task Login_AttemptTripsLockout_ReturnsInvalidCredentialsAndSendsLockedEmailOnce()
    {
        var user = CreateTestUser();
        user.Email = user.UserName;
        _userManager.FindByNameAsync(user.UserName!).Returns(user);
        _signInManager.CheckPasswordSignInAsync(user, "wrong-password", true)
            .Returns(SignInResult.LockedOut);

        var result = await _sut.Login(user.UserName!, "wrong-password");

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.LoginInvalidCredentials, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
        await _templatedEmailSender.Received(1).SendSafeAsync(
            EmailTemplateNames.AccountLocked,
            Arg.Is<AccountLockedModel>(m =>
                m.LockoutDuration == "5 minutes"
                && m.ForgotPasswordUrl == "https://test.example.com/forgot-password"),
            "test@example.com",
            CancellationToken.None);
        await _auditService.Received(1).LogAsync(
            AuditActions.LoginFailure,
            userId: user.Id,
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Is<string?>(m => m != null && m.Contains("lockout_triggered")),
            ct: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Login_AttemptTripsLockout_ClientCancels_StillSendsLockedEmail()
    {
        var user = CreateTestUser();
        user.Email = user.UserName;
        _userManager.FindByNameAsync(user.UserName!).Returns(user);
        _signInManager.CheckPasswordSignInAsync(user, "wrong-password", true)
            .Returns(SignInResult.LockedOut);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await _sut.Login(user.UserName!, "wrong-password", cancellationToken: cts.Token);

        await _templatedEmailSender.Received(1).SendSafeAsync(
            EmailTemplateNames.AccountLocked, Arg.Any<AccountLockedModel>(), "test@example.com", CancellationToken.None);
    }

    [Fact]
    public async Task Login_WithCookies_SetsCookiesWithCorrectValues()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);

        await _sut.Login("test@example.com", "password123", useCookies: true);

        _cookieService.Received(1).SetSecureCookie(
            CookieNames.AccessToken, "access-token", Arg.Any<DateTimeOffset?>());
        _cookieService.Received(1).SetSecureCookie(
            CookieNames.RefreshToken, "refresh-token", Arg.Any<DateTimeOffset?>());
    }

    [Fact]
    public async Task Login_WithoutCookies_DoesNotSetCookies()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);

        await _sut.Login("test@example.com", "password123", useCookies: false);

        _cookieService.DidNotReceive().SetSecureCookie(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTimeOffset?>());
    }

    [Fact]
    public async Task Login_WithRememberMe_SetsIsPersistentOnToken()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);

        await _sut.Login("test@example.com", "password123", useCookies: true, rememberMe: true);

        var storedToken = Assert.Single(_dbContext.RefreshTokens);
        Assert.True(storedToken.IsPersistent);
    }

    [Fact]
    public async Task Login_WithRememberMe_SetsPersistentCookiesWithExpiry()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);

        await _sut.Login("test@example.com", "password123", useCookies: true, rememberMe: true);

        // Access token cookie should have expiry (persistent)
        _cookieService.Received(1).SetSecureCookie(
            CookieNames.AccessToken, "access-token",
            Arg.Is<DateTimeOffset?>(d => d.HasValue));
        // Refresh token cookie should have expiry (persistent)
        _cookieService.Received(1).SetSecureCookie(
            CookieNames.RefreshToken, "refresh-token",
            Arg.Is<DateTimeOffset?>(d => d.HasValue));
    }

    [Fact]
    public async Task Login_WithoutRememberMe_SetsSessionCookiesWithoutExpiry()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);

        await _sut.Login("test@example.com", "password123", useCookies: true, rememberMe: false);

        var storedToken = Assert.Single(_dbContext.RefreshTokens);
        Assert.False(storedToken.IsPersistent);

        // Session cookies: expires should be null
        _cookieService.Received(1).SetSecureCookie(
            CookieNames.AccessToken, "access-token", null);
        _cookieService.Received(1).SetSecureCookie(
            CookieNames.RefreshToken, "refresh-token", null);
    }

    #endregion

    #region Verified sign-in proof

    [Fact]
    public async Task Login_ValidCredentials_RecordsThePasswordCheckAsVerifiedSignIn()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);
        _signInManager.CheckPasswordSignInAsync(user, "password123", true)
            .Returns(_ => AdvanceThen(TimeSpan.FromSeconds(3), SignInResult.Success));
        var checkedAt = _timeProvider.GetUtcNow().AddSeconds(3).UtcDateTime;

        Assert.True((await _sut.Login(user.UserName!, "password123")).IsSuccess);

        var session = await _dbContext.Set<UserSession>().AsNoTracking().SingleAsync();
        Assert.Equal(checkedAt, session.VerifiedSignInAt);
        Assert.True(session.VerifiedSignInAt <= session.CreatedAt);
    }

    [Fact]
    public async Task Login_TwoFactorEnabled_SavesNoSessionBeforeTheCodeIsChecked()
    {
        var user = CreateTestUser();
        user.TwoFactorEnabled = true;
        SetupSuccessfulLogin(user);

        Assert.True((await _sut.Login(user.UserName!, "password123")).Value.RequiresTwoFactor);

        Assert.Empty(await _dbContext.Set<UserSession>().AsNoTracking().ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoFactorLogin_ValidCode_RecordsTheCodeCheckNotTheChallengeAsVerifiedSignIn(bool recovery)
    {
        var user = SetupTwoFactorUser();
        // The seeded challenge was issued a minute ago; the proof is the later code check.
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id);
        _userManager.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, "123456")
            .Returns(_ => AdvanceThen(TimeSpan.FromSeconds(2), true));
        _userManager.RedeemTwoFactorRecoveryCodeAsync(user, "recovery-code")
            .Returns(_ => AdvanceThen(TimeSpan.FromSeconds(2), IdentityResult.Success));
        var checkedAt = _timeProvider.GetUtcNow().AddSeconds(2).UtcDateTime;

        var result = recovery
            ? await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, "recovery-code", false)
            : await _sut.CompleteTwoFactorLoginAsync(challengeToken, "123456", false);

        Assert.True(result.IsSuccess);
        var session = await _dbContext.Set<UserSession>().AsNoTracking().SingleAsync();
        Assert.Equal(checkedAt, session.VerifiedSignInAt);
    }

    [Fact]
    public async Task TwoFactorRecoveryLogin_SlowStepsAfterTheRedemption_DoNotMakeTheProofNewer()
    {
        var user = SetupTwoFactorUser();
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id);
        _userManager.RedeemTwoFactorRecoveryCodeAsync(user, "recovery-code").Returns(IdentityResult.Success);
        var redeemedAt = _timeProvider.GetUtcNow().UtcDateTime;
        _auditService.LogAsync(AuditActions.TwoFactorRecoveryCodeUsed, Arg.Any<Guid?>(), Arg.Any<string?>(),
                Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ => AdvanceThen(TimeSpan.FromMinutes(1), Task.CompletedTask));

        Assert.True((await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, "recovery-code", false)).IsSuccess);

        var session = await _dbContext.Set<UserSession>().AsNoTracking().SingleAsync();
        Assert.Equal(redeemedAt, session.VerifiedSignInAt);
        Assert.Equal(redeemedAt.AddMinutes(1), session.CreatedAt);
    }

    /// <summary>Lets a credential check take time on the fake clock before it answers.</summary>
    private T AdvanceThen<T>(TimeSpan duration, T result)
    {
        _timeProvider.Advance(duration);
        return result;
    }

    #endregion

    #region Register

    [Fact]
    public async Task Register_ValidInput_ReturnsSuccess()
    {
        var input = new RegisterInput("test@example.com", "Password1!", null, null, null);
        _userManager.CreateAsync(Arg.Any<ApplicationUser>(), "Password1!")
            .Returns(callInfo =>
            {
                callInfo.Arg<ApplicationUser>().Id = Guid.NewGuid();
                return IdentityResult.Success;
            });

        var result = await _sut.Register(input);

        Assert.True(result.IsSuccess);
        Assert.NotEqual(Guid.Empty, result.Value);
        // A new account holds no global role by default
        await _userManager.DidNotReceive().AddToRoleAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
        await _userManager.DidNotReceive().AddToRolesAsync(Arg.Any<ApplicationUser>(), Arg.Any<IEnumerable<string>>());
        await _auditService.Received(1).LogAsync(
            AuditActions.Register,
            userId: result.Value,
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("DuplicateEmail")]
    [InlineData("DuplicateUserName")]
    [InlineData("DuplicateUserName", "DuplicateEmail")]
    public async Task Register_EmailTaken_AnswersLikeANewAccountAndEmailsTheOwner(params string[] errorCodes)
    {
        var input = new RegisterInput("test@example.com", "Password1!", null, null, null);
        var attemptedId = Guid.Empty;
        _userManager.CreateAsync(Arg.Do<ApplicationUser>(user => attemptedId = user.Id), "Password1!")
            .Returns(IdentityResult.Failed([.. errorCodes.Select(code => new IdentityError { Code = code })]));

        var result = await _sut.Register(input);

        Assert.True(result.IsSuccess);
        // The id a new account would have got: its version and embedded time must not give the answer away
        Assert.Equal(7, result.Value.Version);
        Assert.Equal(attemptedId, result.Value);
        await _userManager.DidNotReceive().AddToRoleAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
        await AssertNoRegistrationSideEffectsAsync();
        await _templatedEmailSender.Received(1).SendSafeAsync(
            EmailTemplateNames.AccountExists,
            new AccountExistsModel("https://test.example.com/login", "https://test.example.com/forgot-password"),
            "test@example.com", CancellationToken.None);
    }

    [Fact]
    public async Task Register_EmailTakenAndAnotherError_ReturnsGenericFailureWithoutIdentityDetails()
    {
        var input = new RegisterInput("test@example.com", "Password1!", null, null, null);
        _userManager.CreateAsync(Arg.Any<ApplicationUser>(), "Password1!")
            .Returns(IdentityResult.Failed(
                new IdentityError { Code = "DuplicateEmail", Description = "Email 'test@example.com' is already taken." },
                new IdentityError { Code = "InvalidUserName" }));

        var result = await _sut.Register(input);

        Assert.Equal(ErrorMessages.Auth.RegistrationInvalid, result.Error);
        Assert.DoesNotContain("test@example.com", result.Error?.Message);
        await _templatedEmailSender.DidNotReceive().SendSafeAsync(
            Arg.Any<string>(), Arg.Any<AccountExistsModel>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Register_NormalizesPhoneNumber()
    {
        var input = new RegisterInput("test@example.com", "Password1!", null, null, "+420 123 456 789");
        _userManager.CreateAsync(Arg.Any<ApplicationUser>(), "Password1!")
            .Returns(callInfo =>
            {
                callInfo.Arg<ApplicationUser>().Id = Guid.NewGuid();
                return IdentityResult.Success;
            });

        await _sut.Register(input);

        await _userManager.Received(1).CreateAsync(
            Arg.Is<ApplicationUser>(u => u.PhoneNumber == "+420123456789"),
            Arg.Any<string>());
    }

    [Fact]
    public async Task Register_CreateFails_DoesNotAssignRole()
    {
        var input = new RegisterInput("test@example.com", "Password1!", null, null, null);
        _userManager.CreateAsync(Arg.Any<ApplicationUser>(), "Password1!")
            .Returns(IdentityResult.Failed(new IdentityError { Code = "InvalidEmail" }));

        var result = await _sut.Register(input);

        Assert.Equal(ErrorMessages.Auth.RegistrationInvalid, result.Error);
        await _userManager.DidNotReceive().AddToRoleAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
        await AssertNoRegistrationSideEffectsAsync();
    }

    /// <summary>Asserts that a failed registration sent no verification email and wrote no audit entry.</summary>
    private async Task AssertNoRegistrationSideEffectsAsync()
    {
        await _templatedEmailSender.DidNotReceive().SendSafeAsync(
            Arg.Any<string>(), Arg.Any<VerifyEmailModel>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _auditService.DidNotReceive().LogAsync(
            AuditActions.Register,
            userId: Arg.Any<Guid?>(),
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());
        Assert.Empty(_dbContext.EmailTokens);
    }

    #endregion

    #region RefreshToken

    [Fact]
    public async Task RefreshToken_ValidToken_ReturnsNewTokens()
    {
        var userId = Guid.NewGuid();
        var user = CreateTestUser(userId);
        var hashedToken = HashHelper.Sha256("valid-refresh-token");

        _dbContext.AddSessionWithToken(new RefreshToken
        {
            Id = Guid.NewGuid(),
            Token = hashedToken,
            UserId = userId,
            User = user,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime.AddHours(-1),
            ExpiredAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(7),
            IsUsed = false,
            IsInvalidated = false
        });
        await _dbContext.SaveChangesAsync();

        _tokenProvider.GenerateAccessToken(user, Arg.Any<Guid>(), Arg.Any<AccessTokenWindow>()).Returns("new-access-token");
        _tokenProvider.GenerateRefreshToken().Returns("new-refresh-token");

        var result = await _sut.RefreshTokenAsync("valid-refresh-token");

        Assert.True(result.IsSuccess);
        Assert.Equal("new-access-token", result.Value.AccessToken);
        Assert.Equal("new-refresh-token", result.Value.RefreshToken);
    }

    [Fact]
    public async Task RefreshToken_ValidToken_MarksOldTokenAsUsed()
    {
        var userId = Guid.NewGuid();
        var user = CreateTestUser(userId);
        var tokenId = Guid.NewGuid();

        _dbContext.AddSessionWithToken(new RefreshToken
        {
            Id = tokenId,
            Token = HashHelper.Sha256("valid-refresh-token"),
            UserId = userId,
            User = user,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime.AddHours(-1),
            ExpiredAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(7),
            IsUsed = false,
            IsInvalidated = false,
            IsPersistent = true
        });
        await _dbContext.SaveChangesAsync();

        _tokenProvider.GenerateAccessToken(user, Arg.Any<Guid>(), Arg.Any<AccessTokenWindow>()).Returns("new-access");
        _tokenProvider.GenerateRefreshToken().Returns("new-refresh");

        await _sut.RefreshTokenAsync("valid-refresh-token");

        var oldToken = await _dbContext.RefreshTokens.FindAsync(tokenId);
        Assert.True(oldToken!.IsUsed);
    }

    [Fact]
    public async Task RefreshToken_ValidToken_NewTokenInheritsExpiryAndPersistence()
    {
        var userId = Guid.NewGuid();
        var user = CreateTestUser(userId);
        var originalExpiry = _timeProvider.GetUtcNow().UtcDateTime.AddDays(5);

        _dbContext.AddSessionWithToken(new RefreshToken
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256("valid-refresh-token"),
            UserId = userId,
            User = user,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(-2),
            ExpiredAt = originalExpiry,
            IsUsed = false,
            IsInvalidated = false,
            IsPersistent = true
        });
        await _dbContext.SaveChangesAsync();

        _tokenProvider.GenerateAccessToken(user, Arg.Any<Guid>(), Arg.Any<AccessTokenWindow>()).Returns("new-access");
        _tokenProvider.GenerateRefreshToken().Returns("new-refresh");

        await _sut.RefreshTokenAsync("valid-refresh-token");

        var newToken = await _dbContext.RefreshTokens
            .FirstAsync(rt => rt.Token == HashHelper.Sha256("new-refresh"));
        Assert.Equal(originalExpiry, newToken.ExpiredAt);
        Assert.True(newToken.IsPersistent);
        Assert.False(newToken.IsUsed);
        Assert.False(newToken.IsInvalidated);
    }

    [Fact]
    public async Task RefreshToken_WithCookies_SetsCookies()
    {
        var userId = Guid.NewGuid();
        var user = CreateTestUser(userId);

        _dbContext.AddSessionWithToken(new RefreshToken
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256("valid-refresh-token"),
            UserId = userId,
            User = user,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime.AddHours(-1),
            ExpiredAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(7),
            IsUsed = false,
            IsInvalidated = false,
            IsPersistent = true
        });
        await _dbContext.SaveChangesAsync();

        _tokenProvider.GenerateAccessToken(user, Arg.Any<Guid>(), Arg.Any<AccessTokenWindow>()).Returns("new-access");
        _tokenProvider.GenerateRefreshToken().Returns("new-refresh");

        await _sut.RefreshTokenAsync("valid-refresh-token", useCookies: true);

        _cookieService.Received(1).SetSecureCookie(
            CookieNames.AccessToken, "new-access", Arg.Any<DateTimeOffset?>());
        _cookieService.Received(1).SetSecureCookie(
            CookieNames.RefreshToken, "new-refresh", Arg.Any<DateTimeOffset?>());
    }

    [Fact]
    public async Task RefreshToken_ExpiredToken_ReturnsFailure()
    {
        var userId = Guid.NewGuid();
        var user = CreateTestUser(userId, "expired@test.com");
        var hashedToken = HashHelper.Sha256("expired-token");

        _dbContext.Users.Add(user);
        _dbContext.AddSessionWithToken(new RefreshToken
        {
            Id = Guid.NewGuid(),
            Token = hashedToken,
            UserId = userId,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(-10),
            ExpiredAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(-3),
            IsUsed = false,
            IsInvalidated = false
        });
        await _dbContext.SaveChangesAsync();

        var result = await _sut.RefreshTokenAsync("expired-token");

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.TokenExpired, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task RefreshToken_ExpiredToken_MarksAsInvalidatedInDb()
    {
        var userId = Guid.NewGuid();
        var user = CreateTestUser(userId, "expired@test.com");
        var tokenId = Guid.NewGuid();

        _dbContext.Users.Add(user);
        _dbContext.AddSessionWithToken(new RefreshToken
        {
            Id = tokenId,
            Token = HashHelper.Sha256("expired-token"),
            UserId = userId,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(-10),
            ExpiredAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(-3),
            IsUsed = false,
            IsInvalidated = false
        });
        await _dbContext.SaveChangesAsync();

        await _sut.RefreshTokenAsync("expired-token");

        var token = await _dbContext.RefreshTokens.FindAsync(tokenId);
        Assert.True(token!.IsInvalidated);
    }

    [Fact]
    public async Task RefreshToken_InvalidatedToken_ReturnsFailure()
    {
        var userId = Guid.NewGuid();
        var user = CreateTestUser(userId, "invalidated@test.com");
        var hashedToken = HashHelper.Sha256("invalidated-token");

        _dbContext.Users.Add(user);
        _dbContext.AddSessionWithToken(new RefreshToken
        {
            Id = Guid.NewGuid(),
            Token = hashedToken,
            UserId = userId,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime.AddHours(-1),
            ExpiredAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(7),
            IsUsed = false,
            IsInvalidated = true
        });
        await _dbContext.SaveChangesAsync();

        var result = await _sut.RefreshTokenAsync("invalidated-token");

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.TokenInvalidated, result.Error);
    }

    [Fact]
    public async Task RefreshToken_ReusedToken_RevokesAllUserTokensInDb()
    {
        var userId = Guid.NewGuid();
        var user = CreateTestUser(userId, "reused@test.com");

        _dbContext.Users.Add(user);
        _dbContext.AddSessionWithToken(new RefreshToken
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256("reused-token"),
            UserId = userId,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime.AddHours(-1),
            ExpiredAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(7),
            IsUsed = true,
            IsInvalidated = false
        });
        _dbContext.AddSessionWithToken(new RefreshToken
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256("other-valid-token"),
            UserId = userId,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime,
            ExpiredAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(7),
            IsUsed = false,
            IsInvalidated = false
        });
        await _dbContext.SaveChangesAsync();

        _userManager.FindByIdAsync(userId.ToString())
            .Returns(user);

        var result = await _sut.RefreshTokenAsync("reused-token");

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.TokenReused, result.Error);

        // All tokens for this user should be invalidated
        var allTokens = await _dbContext.RefreshTokens
            .Where(rt => rt.UserId == userId)
            .ToListAsync();
        Assert.All(allTokens, t => Assert.True(t.IsInvalidated));
    }

    [Fact]
    public async Task RefreshToken_ReusedToken_RotatesSecurityStamp()
    {
        var userId = Guid.NewGuid();
        var user = CreateTestUser(userId, "reused@test.com");
        user.SecurityStamp = "original-stamp";

        _dbContext.Users.Add(user);
        _dbContext.AddSessionWithToken(new RefreshToken
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256("reused-token"),
            UserId = userId,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime.AddHours(-1),
            ExpiredAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(7),
            IsUsed = true,
            IsInvalidated = false
        });
        await _dbContext.SaveChangesAsync();

        await _sut.RefreshTokenAsync("reused-token");

        var stored = await _dbContext.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
        Assert.NotEqual("original-stamp", stored.SecurityStamp);
        await _hybridCache.Received(1).RemoveAsync(
            CacheKeys.SecurityStamp(userId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefreshToken_FailureWithCookies_ClearsCookies()
    {
        var result = await _sut.RefreshTokenAsync("nonexistent-token", useCookies: true);

        Assert.True(result.IsFailure);
        _cookieService.Received(1).DeleteCookie(CookieNames.AccessToken);
        _cookieService.Received(1).DeleteCookie(CookieNames.RefreshToken);
    }

    [Fact]
    public async Task RefreshToken_FailureWithoutCookies_DoesNotClearCookies()
    {
        var result = await _sut.RefreshTokenAsync("nonexistent-token", useCookies: false);

        Assert.True(result.IsFailure);
        _cookieService.DidNotReceive().DeleteCookie(Arg.Any<string>());
    }

    [Fact]
    public async Task RefreshToken_EmptyString_ReturnsTokenMissing()
    {
        var result = await _sut.RefreshTokenAsync("");

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.TokenMissing, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task RefreshToken_NotFound_ReturnsFailure()
    {
        var result = await _sut.RefreshTokenAsync("nonexistent-token");

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.TokenNotFound, result.Error);
    }

    #endregion

    #region ChangePassword

    [Fact]
    public async Task ChangePassword_Valid_ReturnsSuccess()
    {
        var userId = Guid.NewGuid();
        var user = CreateTestUser(userId);
        _userContext.UserId.Returns(userId);
        _userManager.FindByIdAsync(userId.ToString()).Returns(user);
        _userManager.CheckPasswordAsync(user, "current").Returns(true);
        _userManager.ChangePasswordAsync(user, "current", "newPass1!")
            .Returns(IdentityResult.Success);

        var result = await _sut.ChangePasswordAsync(new ChangePasswordInput("current", "newPass1!"));

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task ChangePassword_Valid_RevokesExistingTokens()
    {
        var userId = Guid.NewGuid();
        var user = CreateTestUser(userId);
        user.SecurityStamp = "original-stamp";
        _dbContext.Users.Add(user);
        _userContext.UserId.Returns(userId);
        _userManager.FindByIdAsync(userId.ToString()).Returns(user);
        _userManager.CheckPasswordAsync(user, "current").Returns(true);
        _userManager.ChangePasswordAsync(user, "current", "newPass1!")
            .Returns(IdentityResult.Success);

        // Seed a refresh token
        _dbContext.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256("existing-token"),
            UserId = userId,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime,
            ExpiredAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(7),
            IsUsed = false,
            IsInvalidated = false
        });
        await _dbContext.SaveChangesAsync();

        await _sut.ChangePasswordAsync(new ChangePasswordInput("current", "newPass1!"));

        var token = Assert.Single(_dbContext.RefreshTokens);
        Assert.True(token.IsInvalidated);
        var stored = await _dbContext.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
        Assert.NotEqual("original-stamp", stored.SecurityStamp);
    }

    [Fact]
    public async Task ChangePassword_WrongCurrentPassword_ReturnsFailure()
    {
        var userId = Guid.NewGuid();
        var user = CreateTestUser(userId);
        _userContext.UserId.Returns(userId);
        _userManager.FindByIdAsync(userId.ToString()).Returns(user);
        _userManager.CheckPasswordAsync(user, "wrong").Returns(false);

        var result = await _sut.ChangePasswordAsync(new ChangePasswordInput("wrong", "newPass1!"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.PasswordIncorrect, result.Error);
    }

    [Fact]
    public async Task ChangePassword_NotAuthenticated_ReturnsUnauthorized()
    {
        _userContext.UserId.Returns((Guid?)null);

        var result = await _sut.ChangePasswordAsync(new ChangePasswordInput("current", "newPass1!"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.NotAuthenticated, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task ChangePassword_UserNotFound_ReturnsUnauthorized()
    {
        var userId = Guid.NewGuid();
        _userContext.UserId.Returns(userId);
        _userManager.FindByIdAsync(userId.ToString()).Returns((ApplicationUser?)null);

        var result = await _sut.ChangePasswordAsync(new ChangePasswordInput("current", "newPass1!"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.UserNotFound, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task ChangePassword_IdentityFails_ReturnsFailure()
    {
        var userId = Guid.NewGuid();
        var user = CreateTestUser(userId);
        _userContext.UserId.Returns(userId);
        _userManager.FindByIdAsync(userId.ToString()).Returns(user);
        _userManager.CheckPasswordAsync(user, "current").Returns(true);
        _userManager.ChangePasswordAsync(user, "current", "newPass1!")
            .Returns(IdentityResult.Failed(new IdentityError
            {
                Code = "PasswordTooShort",
                Description = "Password too common."
            }));

        var result = await _sut.ChangePasswordAsync(new ChangePasswordInput("current", "newPass1!"));

        Assert.True(result.IsFailure);
        // Static error - Identity descriptions must never reach the client
        Assert.Equal(ErrorMessages.Auth.PasswordPolicyViolation, result.Error);
        Assert.DoesNotContain("Password too common", result.Error?.Message);
    }

    #endregion

    #region Logout

    [Fact]
    public async Task Logout_WithAuthenticatedUser_ClearsCookiesAndRevokesTokens()
    {
        var userId = Guid.NewGuid();
        _userContext.UserId.Returns(userId);
        _userManager.FindByIdAsync(userId.ToString())
            .Returns(CreateTestUser(userId));

        // Seed a token to verify revocation
        _dbContext.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256("active-token"),
            UserId = userId,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime,
            ExpiredAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(7),
            IsUsed = false,
            IsInvalidated = false
        });
        await _dbContext.SaveChangesAsync();

        await _sut.Logout();

        _cookieService.Received(1).DeleteCookie(CookieNames.AccessToken);
        _cookieService.Received(1).DeleteCookie(CookieNames.RefreshToken);

        var token = Assert.Single(_dbContext.RefreshTokens);
        Assert.True(token.IsInvalidated);
    }

    [Fact]
    public async Task Logout_WithAuthenticatedUser_RotatesSecurityStampAndClearsCache()
    {
        var userId = Guid.NewGuid();
        var user = CreateTestUser(userId);
        user.SecurityStamp = "original-stamp";
        _dbContext.Users.Add(user);
        await _dbContext.SaveChangesAsync();
        _userContext.UserId.Returns(userId);

        await _sut.Logout();

        var stored = await _dbContext.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
        Assert.NotEqual("original-stamp", stored.SecurityStamp);
        await _hybridCache.Received(1).RemoveAsync(
            CacheKeys.SecurityStamp(userId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Logout_WithoutAuthenticatedUser_ClearsCookiesOnly()
    {
        var userId = Guid.NewGuid();
        var user = CreateTestUser(userId);
        user.SecurityStamp = "original-stamp";
        _dbContext.Users.Add(user);
        await _dbContext.SaveChangesAsync();
        _userContext.UserId.Returns((Guid?)null);

        var result = await _sut.Logout();

        Assert.Equal(ErrorMessages.Auth.NotAuthenticated, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
        _cookieService.Received(1).DeleteCookie(CookieNames.AccessToken);
        _cookieService.Received(1).DeleteCookie(CookieNames.RefreshToken);
        var stored = await _dbContext.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
        Assert.Equal("original-stamp", stored.SecurityStamp);
        await _hybridCache.DidNotReceive().RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Logout_RefreshTokenOnly_RevokesTheSession(bool alreadyRotated)
    {
        var userId = await SeedLogoutTokenAsync(isUsed: alreadyRotated);

        var result = await _sut.Logout("logout-token");

        Assert.True(result.IsSuccess);
        Assert.True((await _dbContext.RefreshTokens.AsNoTracking().SingleAsync()).IsInvalidated);
        Assert.NotEqual("original-stamp", (await _dbContext.Users.AsNoTracking().SingleAsync()).SecurityStamp);
        _cookieService.Received(1).DeleteCookie(CookieNames.RefreshToken);
        await AssertAuditedWithoutTheRequestToken(AuditActions.Logout, userId);
    }

    [Theory]
    [InlineData("unknown-token", false, false, false)]
    [InlineData("logout-token", true, false, false)]
    [InlineData("logout-token", false, true, false)]
    [InlineData("logout-token", false, false, true)]
    public async Task Logout_InvalidRefreshToken_FailsAndClearsCookies(string token, bool isInvalidated, bool isExpired,
        bool isSessionRevoked)
    {
        await SeedLogoutTokenAsync(isInvalidated: isInvalidated, isExpired: isExpired, isSessionRevoked: isSessionRevoked);

        var result = await _sut.Logout(token);

        Assert.Equal(ErrorMessages.Auth.NotAuthenticated, result.Error);
        Assert.Equal("original-stamp", (await _dbContext.Users.AsNoTracking().SingleAsync()).SecurityStamp);
        _cookieService.Received(1).DeleteCookie(CookieNames.AccessToken);
        _cookieService.Received(1).DeleteCookie(CookieNames.RefreshToken);
    }

    /// <summary>Seeds a user with the refresh token <c>logout-token</c>, while the caller is not authenticated.</summary>
    private async Task<Guid> SeedLogoutTokenAsync(
        bool isUsed = false, bool isInvalidated = false, bool isExpired = false, bool isSessionRevoked = false)
    {
        var user = CreateTestUser(Guid.NewGuid());
        user.SecurityStamp = "original-stamp";
        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        var token = new RefreshToken
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256("logout-token"),
            UserId = user.Id,
            SessionId = Guid.NewGuid(),
            CreatedAt = utcNow.AddDays(-2),
            ExpiredAt = isExpired ? utcNow.AddSeconds(-1) : utcNow.AddDays(1),
            IsUsed = isUsed,
            IsInvalidated = isInvalidated
        };
        var session = new UserSession
        {
            Id = token.SessionId!.Value,
            UserId = user.Id,
            CreatedAt = token.CreatedAt,
            ExpiresAt = token.ExpiredAt,
            IsPersistent = token.IsPersistent,
            RevokedAt = isSessionRevoked ? utcNow : null
        };
        _dbContext.Users.Add(user);
        _dbContext.Set<UserSession>().Add(session);
        _dbContext.RefreshTokens.Add(token);
        await _dbContext.SaveChangesAsync();
        _userContext.UserId.Returns((Guid?)null);
        return user.Id;
    }

    #endregion

    #region ForgotPassword

    /// <summary>Runs the request to its end by letting its minimum duration pass.</summary>
    private async Task<Result> ForgotPasswordAsync(string email, CancellationToken cancellationToken = default)
    {
        var request = _sut.ForgotPasswordAsync(email, cancellationToken);
        _timeProvider.Advance(AuthenticationService.ForgotPasswordMinimumDuration);
        return await request;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForgotPassword_AnswersOnlyAfterMinimumDuration(bool accountExists)
    {
        var user = CreateTestUser();
        _userManager.FindByEmailAsync("test@example.com").Returns(accountExists ? user : null);
        _userManager.GeneratePasswordResetTokenAsync(user).Returns("reset-token");

        var request = _sut.ForgotPasswordAsync("test@example.com");
        _timeProvider.Advance(AuthenticationService.ForgotPasswordMinimumDuration - TimeSpan.FromMilliseconds(1));
        Assert.False(request.IsCompleted);

        _timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True((await request).IsSuccess);
    }

    [Fact]
    public async Task ForgotPassword_ExistingUser_RendersTemplateAndSendsEmail()
    {
        var user = CreateTestUser();
        _userManager.FindByEmailAsync("test@example.com").Returns(user);
        _userManager.GeneratePasswordResetTokenAsync(user).Returns("reset-token-123");

        var result = await ForgotPasswordAsync("test@example.com");

        Assert.True(result.IsSuccess);
        await _templatedEmailSender.Received(1).SendSafeAsync(
            "reset-password",
            Arg.Is<ResetPasswordModel>(m => m.ResetUrl.Contains("https://test.example.com/reset-password?token=")),
            "test@example.com",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ForgotPassword_NonExistentUser_ReturnsSuccessWithoutEmail()
    {
        _userManager.FindByEmailAsync("unknown@example.com").Returns((ApplicationUser?)null);

        var result = await ForgotPasswordAsync("unknown@example.com");

        Assert.True(result.IsSuccess);
        await _templatedEmailSender.DidNotReceiveWithAnyArgs().SendSafeAsync<object>(
            default!, default!, default!, default);
    }

    [Fact]
    public async Task ForgotPassword_ResetUrlDoesNotContainEmail()
    {
        var user = CreateTestUser();
        _userManager.FindByEmailAsync("test@example.com").Returns(user);
        _userManager.GeneratePasswordResetTokenAsync(user).Returns("reset-token");

        await ForgotPasswordAsync("test@example.com");

        await _templatedEmailSender.Received(1).SendSafeAsync(
            "reset-password",
            Arg.Is<ResetPasswordModel>(m =>
                m.ResetUrl.Contains("https://test.example.com/reset-password?token=") &&
                !m.ResetUrl.Contains("email=")),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ForgotPassword_StoresEmailTokenInDatabase()
    {
        var user = CreateTestUser();
        _userManager.FindByEmailAsync("test@example.com").Returns(user);
        _userManager.GeneratePasswordResetTokenAsync(user).Returns("reset-token");

        await ForgotPasswordAsync("test@example.com");

        var storedToken = Assert.Single(_dbContext.EmailTokens);
        Assert.Equal(user.Id, storedToken.UserId);
        Assert.Equal("reset-token", storedToken.IdentityToken);
        Assert.Equal(EmailTokenPurpose.PasswordReset, storedToken.Purpose);
        Assert.False(storedToken.IsUsed);
    }

    #endregion

    #region ResetPassword

    private async Task<string> SeedEmailTokenAsync(Guid userId, string identityToken, EmailTokenPurpose purpose, bool isUsed = false, int expiresInHours = 24)
    {
        var rawToken = "opaque-test-token-" + Guid.NewGuid().ToString("N");
        _dbContext.EmailTokens.Add(new EmailToken
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256(rawToken),
            IdentityToken = identityToken,
            Purpose = purpose,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime,
            ExpiresAt = _timeProvider.GetUtcNow().UtcDateTime.AddHours(expiresInHours),
            IsUsed = isUsed,
            UserId = userId
        });
        await _dbContext.SaveChangesAsync();
        return rawToken;
    }

    [Fact]
    public async Task ResetPassword_ValidInput_ReturnsSuccess()
    {
        var user = CreateTestUser();
        user.InvitedAt = DateTime.UnixEpoch;
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        var rawToken = await SeedEmailTokenAsync(user.Id, "identity-reset-token", EmailTokenPurpose.PasswordReset);
        _userManager.ResetPasswordAsync(user, "identity-reset-token", "NewPass1!")
            .Returns(IdentityResult.Success);

        var result = await _sut.ResetPasswordAsync(
            new ResetPasswordInput(rawToken, "NewPass1!"));

        Assert.True(result.IsSuccess);
        Assert.Null(user.InvitedAt);
    }

    [Fact]
    public async Task ResetPassword_ValidInput_MarksEmailTokenAsUsed()
    {
        var user = CreateTestUser();
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        var rawToken = await SeedEmailTokenAsync(user.Id, "identity-reset-token", EmailTokenPurpose.PasswordReset);
        _userManager.ResetPasswordAsync(user, "identity-reset-token", "NewPass1!")
            .Returns(IdentityResult.Success);

        await _sut.ResetPasswordAsync(new ResetPasswordInput(rawToken, "NewPass1!"));

        var emailToken = Assert.Single(_dbContext.EmailTokens);
        Assert.True(emailToken.IsUsed);
    }

    [Fact]
    public async Task ResetPassword_ValidInput_RevokesAllRefreshTokens()
    {
        var userId = Guid.NewGuid();
        var user = CreateTestUser(userId);
        _userManager.FindByIdAsync(userId.ToString()).Returns(user);
        var rawToken = await SeedEmailTokenAsync(userId, "identity-reset-token", EmailTokenPurpose.PasswordReset);
        _userManager.ResetPasswordAsync(user, "identity-reset-token", "NewPass1!")
            .Returns(IdentityResult.Success);

        _dbContext.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256("existing-token"),
            UserId = userId,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime,
            ExpiredAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(7),
            IsUsed = false,
            IsInvalidated = false
        });
        await _dbContext.SaveChangesAsync();

        await _sut.ResetPasswordAsync(new ResetPasswordInput(rawToken, "NewPass1!"));

        var token = Assert.Single(_dbContext.RefreshTokens);
        Assert.True(token.IsInvalidated);
    }

    [Fact]
    public async Task ResetPassword_TokenSaveFails_StillRevokesSessionsAndPropagates()
    {
        var userId = Guid.NewGuid();
        var user = CreateTestUser(userId);
        _userManager.FindByIdAsync(userId.ToString()).Returns(user);
        var rawToken = await SeedEmailTokenAsync(userId, "identity-reset-token", EmailTokenPurpose.PasswordReset);
        _userManager.ResetPasswordAsync(user, "identity-reset-token", "NewPass1!")
            .Returns(IdentityResult.Success);

        _dbContext.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256("existing-token"),
            UserId = userId,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime,
            ExpiredAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(7),
            IsUsed = false,
            IsInvalidated = false
        });
        await _dbContext.SaveChangesAsync();
        _emailTokenSaveFailure.Armed = true;

        var exception = await Record.ExceptionAsync(() =>
            _sut.ResetPasswordAsync(new ResetPasswordInput(rawToken, "NewPass1!")));

        Assert.IsType<InvalidOperationException>(exception);
        var token = Assert.Single(_dbContext.RefreshTokens.AsNoTracking());
        Assert.True(token.IsInvalidated);
    }

    [Fact]
    public async Task ResetPassword_InvalidOpaqueToken_ReturnsFailure()
    {
        var result = await _sut.ResetPasswordAsync(
            new ResetPasswordInput("nonexistent-opaque-token", "NewPass1!"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.ResetPasswordFailed, result.Error);
    }

    [Fact]
    public async Task ResetPassword_UsedToken_ReturnsFailure()
    {
        var user = CreateTestUser();
        var rawToken = await SeedEmailTokenAsync(user.Id, "identity-token", EmailTokenPurpose.PasswordReset, isUsed: true);

        var result = await _sut.ResetPasswordAsync(
            new ResetPasswordInput(rawToken, "NewPass1!"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.ResetPasswordFailed, result.Error);
    }

    [Fact]
    public async Task ResetPassword_ExpiredToken_ReturnsFailure()
    {
        var user = CreateTestUser();
        var rawToken = await SeedEmailTokenAsync(user.Id, "identity-token", EmailTokenPurpose.PasswordReset, expiresInHours: -1);

        var result = await _sut.ResetPasswordAsync(
            new ResetPasswordInput(rawToken, "NewPass1!"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.ResetPasswordFailed, result.Error);
    }

    [Fact]
    public async Task ResetPassword_WrongPurpose_ReturnsFailure()
    {
        var user = CreateTestUser();
        var rawToken = await SeedEmailTokenAsync(user.Id, "identity-token", EmailTokenPurpose.EmailVerification);

        var result = await _sut.ResetPasswordAsync(
            new ResetPasswordInput(rawToken, "NewPass1!"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.ResetPasswordFailed, result.Error);
    }

    [Fact]
    public async Task ResetPassword_InvalidIdentityToken_ReturnsTokenInvalidError()
    {
        var user = CreateTestUser();
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        var rawToken = await SeedEmailTokenAsync(user.Id, "bad-identity-token", EmailTokenPurpose.PasswordReset);
        _userManager.ResetPasswordAsync(user, "bad-identity-token", "NewPass1!")
            .Returns(IdentityResult.Failed(new IdentityError { Code = "InvalidToken", Description = "Invalid token." }));

        var result = await _sut.ResetPasswordAsync(
            new ResetPasswordInput(rawToken, "NewPass1!"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.ResetPasswordTokenInvalid, result.Error);
    }

    [Fact]
    public async Task ResetPassword_PasswordPolicyFailure_ReturnsGenericPolicyError()
    {
        var user = CreateTestUser();
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        var rawToken = await SeedEmailTokenAsync(user.Id, "identity-token", EmailTokenPurpose.PasswordReset);
        _userManager.ResetPasswordAsync(user, "identity-token", "weak")
            .Returns(IdentityResult.Failed(new IdentityError
            {
                Code = "PasswordTooShort",
                Description = "Password too short."
            }));

        var result = await _sut.ResetPasswordAsync(
            new ResetPasswordInput(rawToken, "weak"));

        Assert.True(result.IsFailure);
        // Static error - Identity descriptions must never reach the client
        Assert.Equal(ErrorMessages.Auth.PasswordPolicyViolation, result.Error);
        Assert.DoesNotContain("Password too short", result.Error?.Message);
    }

    [Fact]
    public async Task ResetPassword_DoesNotVerifyCandidatePasswordAgainstCurrentOne()
    {
        // A reset-token holder must not be able to use the endpoint as a password oracle:
        // the service never calls CheckPasswordAsync, and resetting to the current password succeeds.
        var user = CreateTestUser();
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        var rawToken = await SeedEmailTokenAsync(user.Id, "identity-reset-token", EmailTokenPurpose.PasswordReset);
        _userManager.ResetPasswordAsync(user, "identity-reset-token", "CurrentPass1!")
            .Returns(IdentityResult.Success);

        var result = await _sut.ResetPasswordAsync(new ResetPasswordInput(rawToken, "CurrentPass1!"));

        Assert.True(result.IsSuccess);
        await _userManager.DidNotReceive().CheckPasswordAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
    }

    #endregion

    #region VerifyEmail

    [Fact]
    public async Task VerifyEmail_ValidInput_ReturnsSuccess()
    {
        var user = CreateTestUser();
        user.EmailConfirmed = false;
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        var rawToken = await SeedEmailTokenAsync(user.Id, "identity-confirm-token", EmailTokenPurpose.EmailVerification);
        _userManager.ConfirmEmailAsync(user, "identity-confirm-token").Returns(IdentityResult.Success);

        var result = await _sut.VerifyEmailAsync(new VerifyEmailInput(rawToken));

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task VerifyEmail_ValidInput_MarksEmailTokenAsUsed()
    {
        var user = CreateTestUser();
        user.EmailConfirmed = false;
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        var rawToken = await SeedEmailTokenAsync(user.Id, "identity-confirm-token", EmailTokenPurpose.EmailVerification);
        _userManager.ConfirmEmailAsync(user, "identity-confirm-token").Returns(IdentityResult.Success);

        await _sut.VerifyEmailAsync(new VerifyEmailInput(rawToken));

        var emailToken = Assert.Single(_dbContext.EmailTokens);
        Assert.True(emailToken.IsUsed);
    }

    [Fact]
    public async Task VerifyEmail_InvalidOpaqueToken_ReturnsFailure()
    {
        var result = await _sut.VerifyEmailAsync(
            new VerifyEmailInput("nonexistent-opaque-token"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.EmailVerificationFailed, result.Error);
    }

    [Fact]
    public async Task VerifyEmail_AlreadyVerified_ReturnsFailure()
    {
        var user = CreateTestUser();
        user.EmailConfirmed = true;
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        var rawToken = await SeedEmailTokenAsync(user.Id, "identity-confirm-token", EmailTokenPurpose.EmailVerification);

        var result = await _sut.VerifyEmailAsync(new VerifyEmailInput(rawToken));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.EmailAlreadyVerified, result.Error);
    }

    [Fact]
    public async Task VerifyEmail_UsedToken_ReturnsFailure()
    {
        var user = CreateTestUser();
        var rawToken = await SeedEmailTokenAsync(user.Id, "identity-token", EmailTokenPurpose.EmailVerification, isUsed: true);

        var result = await _sut.VerifyEmailAsync(new VerifyEmailInput(rawToken));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.EmailVerificationFailed, result.Error);
    }

    [Fact]
    public async Task VerifyEmail_ExpiredToken_ReturnsFailure()
    {
        var user = CreateTestUser();
        var rawToken = await SeedEmailTokenAsync(user.Id, "identity-token", EmailTokenPurpose.EmailVerification, expiresInHours: -1);

        var result = await _sut.VerifyEmailAsync(new VerifyEmailInput(rawToken));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.EmailVerificationFailed, result.Error);
    }

    [Fact]
    public async Task VerifyEmail_WrongPurpose_ReturnsFailure()
    {
        var user = CreateTestUser();
        var rawToken = await SeedEmailTokenAsync(user.Id, "identity-token", EmailTokenPurpose.PasswordReset);

        var result = await _sut.VerifyEmailAsync(new VerifyEmailInput(rawToken));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.EmailVerificationFailed, result.Error);
    }

    [Fact]
    public async Task VerifyEmail_InvalidIdentityToken_ReturnsFailure()
    {
        var user = CreateTestUser();
        user.EmailConfirmed = false;
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        var rawToken = await SeedEmailTokenAsync(user.Id, "bad-identity-token", EmailTokenPurpose.EmailVerification);
        _userManager.ConfirmEmailAsync(user, "bad-identity-token")
            .Returns(IdentityResult.Failed(new IdentityError { Description = "Invalid token." }));

        var result = await _sut.VerifyEmailAsync(new VerifyEmailInput(rawToken));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.EmailVerificationFailed, result.Error);
    }

    #endregion

    #region ResendVerification

    [Fact]
    public async Task ResendVerification_UnverifiedUser_RendersTemplateAndSendsEmail()
    {
        var userId = Guid.NewGuid();
        var user = CreateTestUser(userId);
        user.Email = "test@example.com";
        user.EmailConfirmed = false;
        _userContext.UserId.Returns(userId);
        _userManager.FindByIdAsync(userId.ToString()).Returns(user);
        _userManager.GenerateEmailConfirmationTokenAsync(user).Returns("confirm-token");

        var result = await _sut.ResendVerificationEmailAsync();

        Assert.True(result.IsSuccess);
        await _templatedEmailSender.Received(1).SendSafeAsync(
            "verify-email",
            Arg.Is<VerifyEmailModel>(m => m.VerifyUrl.Contains("https://test.example.com/verify-email?token=")),
            "test@example.com",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResendVerification_AlreadyVerified_ReturnsFailure()
    {
        var userId = Guid.NewGuid();
        var user = CreateTestUser(userId);
        user.EmailConfirmed = true;
        _userContext.UserId.Returns(userId);
        _userManager.FindByIdAsync(userId.ToString()).Returns(user);

        var result = await _sut.ResendVerificationEmailAsync();

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.EmailAlreadyVerified, result.Error);
    }

    [Fact]
    public async Task ResendVerification_NotAuthenticated_ReturnsUnauthorized()
    {
        _userContext.UserId.Returns((Guid?)null);

        var result = await _sut.ResendVerificationEmailAsync();

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.NotAuthenticated, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task ResendVerification_UserNotFound_ReturnsUnauthorized()
    {
        var userId = Guid.NewGuid();
        _userContext.UserId.Returns(userId);
        _userManager.FindByIdAsync(userId.ToString()).Returns((ApplicationUser?)null);

        var result = await _sut.ResendVerificationEmailAsync();

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.UserNotFound, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
    }

    #endregion

    #region Login_TwoFactor

    [Fact]
    public async Task Login_TwoFactorEnabled_ReturnsChallengeToken()
    {
        var user = CreateTestUser();
        user.TwoFactorEnabled = true;
        SetupSuccessfulLogin(user);

        var result = await _sut.Login("test@example.com", "password123");

        Assert.True(result.IsSuccess);
        Assert.True(result.Value.RequiresTwoFactor);
        Assert.NotNull(result.Value.ChallengeToken);
        Assert.Null(result.Value.Tokens);
    }

    [Fact]
    public async Task Login_TwoFactorEnabled_StoresChallengeInDatabase()
    {
        var user = CreateTestUser();
        user.TwoFactorEnabled = true;
        SetupSuccessfulLogin(user);

        var result = await _sut.Login("test@example.com", "password123");

        var challenge = Assert.Single(_dbContext.TwoFactorChallenges);
        Assert.Equal(user.Id, challenge.UserId);
        Assert.False(challenge.IsUsed);
        Assert.Equal(0, challenge.FailedAttempts);
        Assert.Equal(HashHelper.Sha256(result.Value.ChallengeToken!), challenge.Token);
    }

    [Fact]
    public async Task Login_TwoFactorEnabled_ChallengeExpiresAfterConfiguredLifetime()
    {
        var user = CreateTestUser();
        user.TwoFactorEnabled = true;
        SetupSuccessfulLogin(user);

        await _sut.Login("test@example.com", "password123");

        var challenge = Assert.Single(_dbContext.TwoFactorChallenges);
        var expectedExpiry = _timeProvider.GetUtcNow().UtcDateTime.AddMinutes(5);
        Assert.Equal(expectedExpiry, challenge.ExpiresAt);
    }

    [Fact]
    public async Task Login_TwoFactorEnabled_RememberMeCarriedForward()
    {
        var user = CreateTestUser();
        user.TwoFactorEnabled = true;
        SetupSuccessfulLogin(user);

        await _sut.Login("test@example.com", "password123", rememberMe: true);

        var challenge = Assert.Single(_dbContext.TwoFactorChallenges);
        Assert.True(challenge.IsRememberMe);
    }

    [Fact]
    public async Task Login_TwoFactorEnabled_DoesNotLogLoginSuccess()
    {
        var user = CreateTestUser();
        user.TwoFactorEnabled = true;
        SetupSuccessfulLogin(user);

        await _sut.Login("test@example.com", "password123");

        await _auditService.DidNotReceive().LogAsync(
            AuditActions.LoginSuccess,
            userId: Arg.Any<Guid?>(),
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());
    }

    #endregion

    #region CompleteTwoFactorLogin

    [Fact]
    public async Task CompleteTwoFactorLogin_ValidCode_ReturnsTokens()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, "123456")
            .Returns(true);

        var result = await _sut.CompleteTwoFactorLoginAsync(challengeToken, "123456", false);

        Assert.True(result.IsSuccess);
        Assert.Equal("access-token", result.Value.AccessToken);
        Assert.Equal("refresh-token", result.Value.RefreshToken);
    }

    [Fact]
    public async Task CompleteTwoFactorLogin_ValidCode_MarksChallengeAsUsed()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, "123456")
            .Returns(true);

        await _sut.CompleteTwoFactorLoginAsync(challengeToken, "123456", false);

        var challenge = Assert.Single(_dbContext.TwoFactorChallenges);
        Assert.True(challenge.IsUsed);
    }

    [Fact]
    public async Task CompleteTwoFactorLogin_ValidCode_LogsAuditSuccess()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, "123456")
            .Returns(true);

        await _sut.CompleteTwoFactorLoginAsync(challengeToken, "123456", false);

        await _auditService.Received(1).LogAsync(
            AuditActions.TwoFactorLoginSuccess,
            userId: user.Id,
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CompleteTwoFactorLogin_InvalidCode_ReturnsUnauthorized()
    {
        var user = CreateTestUser();
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, "000000")
            .Returns(false);

        var result = await _sut.CompleteTwoFactorLoginAsync(challengeToken, "000000", false);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.TwoFactor.InvalidCode, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task CompleteTwoFactorLogin_InvalidCode_IncrementsFailedAttempts()
    {
        var user = CreateTestUser();
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, "000000")
            .Returns(false);

        await _sut.CompleteTwoFactorLoginAsync(challengeToken, "000000", false);

        var challenge = Assert.Single(_dbContext.TwoFactorChallenges);
        Assert.Equal(1, challenge.FailedAttempts);
    }

    [Fact]
    public async Task CompleteTwoFactorLogin_LockedOutAfterChallenge_ValidCode_AnswersLikeInvalidCode()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.IsLockedOutAsync(user).Returns(true);
        _userManager.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, "123456")
            .Returns(true);

        var result = await _sut.CompleteTwoFactorLoginAsync(challengeToken, "123456", true);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.TwoFactor.InvalidCode, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
        await _userManager.DidNotReceive().VerifyTwoFactorTokenAsync(
            Arg.Any<ApplicationUser>(), Arg.Any<string>(), Arg.Any<string>());
        await _tokenProvider.DidNotReceive().GenerateAccessToken(Arg.Any<ApplicationUser>(), Arg.Any<Guid>(), Arg.Any<AccessTokenWindow>());
        Assert.Empty(_dbContext.RefreshTokens);
        var challenge = Assert.Single(_dbContext.TwoFactorChallenges);
        Assert.False(challenge.IsUsed);
        Assert.Equal(1, challenge.FailedAttempts);

        Assert.Single(_auditService.ReceivedCalls());
        await _auditService.Received(1).LogAsync(
            AuditActions.TwoFactorLoginFailure,
            userId: user.Id,
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Is<string?>(m => m != null && m.Contains("account_locked")),
            ct: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CompleteTwoFactorLogin_ChallengeNotFound_ReturnsUnauthorized()
    {
        var result = await _sut.CompleteTwoFactorLoginAsync("invalid-token", "123456", false);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.TwoFactor.ChallengeNotFound, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task CompleteTwoFactorLogin_ExpiredChallenge_ReturnsUnauthorized()
    {
        var user = CreateTestUser();
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id, isExpired: true);

        var result = await _sut.CompleteTwoFactorLoginAsync(challengeToken, "123456", false);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.TwoFactor.ChallengeNotFound, result.Error);
    }

    [Fact]
    public async Task CompleteTwoFactorLogin_UsedChallenge_ReturnsUnauthorized()
    {
        var user = CreateTestUser();
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id, isUsed: true);

        var result = await _sut.CompleteTwoFactorLoginAsync(challengeToken, "123456", false);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.TwoFactor.ChallengeNotFound, result.Error);
    }

    [Fact]
    public async Task CompleteTwoFactorLogin_LockedChallenge_ReturnsChallengeLocked()
    {
        var user = CreateTestUser();
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id, failedAttempts: 5);

        var result = await _sut.CompleteTwoFactorLoginAsync(challengeToken, "123456", false);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.TwoFactor.ChallengeLocked, result.Error);
    }

    [Fact]
    public async Task CompleteTwoFactorLogin_UserNotFound_ReturnsUnauthorized()
    {
        var userId = Guid.NewGuid();
        var challengeToken = await SeedTwoFactorChallengeAsync(userId);
        _userManager.FindByIdAsync(userId.ToString()).Returns((ApplicationUser?)null);

        var result = await _sut.CompleteTwoFactorLoginAsync(challengeToken, "123456", false);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.UserNotFound, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
        AssertSingleTwoFactorFailure("authenticator", "user_not_found");
    }

    [Fact]
    public async Task CompleteTwoFactorLogin_InvalidCode_LogsAuditFailure()
    {
        var user = CreateTestUser();
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, "000000")
            .Returns(false);

        await _sut.CompleteTwoFactorLoginAsync(challengeToken, "000000", false);

        await _auditService.Received(1).LogAsync(
            AuditActions.TwoFactorLoginFailure,
            userId: user.Id,
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CompleteTwoFactorLogin_RememberMe_UsesCorrectLifetime()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id, isRememberMe: true);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, "123456")
            .Returns(true);

        await _sut.CompleteTwoFactorLoginAsync(challengeToken, "123456", false);

        var refreshToken = _dbContext.RefreshTokens.Single();
        Assert.True(refreshToken.IsPersistent);
        var expectedExpiry = _timeProvider.GetUtcNow().UtcDateTime.AddDays(7);
        Assert.Equal(expectedExpiry, refreshToken.ExpiredAt);
    }

    #endregion

    #region CompleteTwoFactorRecoveryLogin

    [Fact]
    public async Task CompleteTwoFactorRecoveryLogin_ValidCode_ReturnsTokens()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.RedeemTwoFactorRecoveryCodeAsync(user, "RECOVERY-01")
            .Returns(IdentityResult.Success);

        var result = await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, "RECOVERY-01", false);

        Assert.True(result.IsSuccess);
        Assert.Equal("access-token", result.Value.AccessToken);
    }

    [Fact]
    public async Task CompleteTwoFactorRecoveryLogin_ValidCode_LogsBothAuditEvents()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.RedeemTwoFactorRecoveryCodeAsync(user, "RECOVERY-01")
            .Returns(IdentityResult.Success);

        await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, "RECOVERY-01", false);

        await _auditService.Received(1).LogAsync(
            AuditActions.TwoFactorRecoveryCodeUsed,
            userId: user.Id,
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());
        await _auditService.Received(1).LogAsync(
            AuditActions.TwoFactorLoginSuccess,
            userId: user.Id,
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CompleteTwoFactorRecoveryLogin_InvalidCode_ReturnsUnauthorized()
    {
        var user = CreateTestUser();
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.RedeemTwoFactorRecoveryCodeAsync(user, "INVALID")
            .Returns(IdentityResult.Failed(new IdentityError { Description = "Invalid" }));

        var result = await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, "INVALID", false);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.TwoFactor.RecoveryCodeInvalid, result.Error);
        // An Identity failure other than RecoveryCodeRedemptionFailed means the code was right but its use was not saved
        AssertSingleTwoFactorFailure("recovery_code", "code_not_saved");
    }

    [Fact]
    public async Task CompleteTwoFactorRecoveryLogin_InvalidCode_IncrementsFailedAttempts()
    {
        var user = CreateTestUser();
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.RedeemTwoFactorRecoveryCodeAsync(user, "INVALID")
            .Returns(IdentityResult.Failed(new IdentityError { Description = "Invalid" }));

        await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, "INVALID", false);

        var challenge = Assert.Single(_dbContext.TwoFactorChallenges);
        Assert.Equal(1, challenge.FailedAttempts);
    }

    [Fact]
    public async Task CompleteTwoFactorRecoveryLogin_LockedOutAfterChallenge_ValidCode_AnswersLikeInvalidCode()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.IsLockedOutAsync(user).Returns(true);
        _userManager.RedeemTwoFactorRecoveryCodeAsync(user, "RECOVERY-01")
            .Returns(IdentityResult.Success);

        var result = await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, "RECOVERY-01", true);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.TwoFactor.RecoveryCodeInvalid, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
        await _userManager.DidNotReceive().RedeemTwoFactorRecoveryCodeAsync(
            Arg.Any<ApplicationUser>(), Arg.Any<string>());
        await _tokenProvider.DidNotReceive().GenerateAccessToken(Arg.Any<ApplicationUser>(), Arg.Any<Guid>(), Arg.Any<AccessTokenWindow>());
        Assert.Empty(_dbContext.RefreshTokens);
        var challenge = Assert.Single(_dbContext.TwoFactorChallenges);
        Assert.False(challenge.IsUsed);
        Assert.Equal(1, challenge.FailedAttempts);

        Assert.Single(_auditService.ReceivedCalls());
        await _auditService.Received(1).LogAsync(
            AuditActions.TwoFactorLoginFailure,
            userId: user.Id,
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Is<string?>(m => m != null && m.Contains("account_locked")),
            ct: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CompleteTwoFactorRecoveryLogin_ChallengeNotFound_ReturnsUnauthorized()
    {
        var result = await _sut.CompleteTwoFactorRecoveryLoginAsync("invalid-token", "RECOVERY-01", false);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.TwoFactor.ChallengeNotFound, result.Error);
    }

    [Fact]
    public async Task CompleteTwoFactorRecoveryLogin_ValidCode_MarksChallengeAsUsed()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.RedeemTwoFactorRecoveryCodeAsync(user, "RECOVERY-01")
            .Returns(IdentityResult.Success);

        await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, "RECOVERY-01", false);

        var challenge = Assert.Single(_dbContext.TwoFactorChallenges);
        Assert.True(challenge.IsUsed);
    }

    [Fact]
    public async Task CompleteTwoFactorRecoveryLogin_RememberMe_UsesCorrectLifetime()
    {
        var user = CreateTestUser();
        SetupSuccessfulLogin(user);
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id, isRememberMe: true);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.RedeemTwoFactorRecoveryCodeAsync(user, "RECOVERY-01")
            .Returns(IdentityResult.Success);

        await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, "RECOVERY-01", false);

        var refreshToken = _dbContext.RefreshTokens.Single();
        Assert.True(refreshToken.IsPersistent);
        var expectedExpiry = _timeProvider.GetUtcNow().UtcDateTime.AddDays(7);
        Assert.Equal(expectedExpiry, refreshToken.ExpiredAt);
    }

    [Fact]
    public async Task CompleteTwoFactorRecoveryLogin_ExpiredChallenge_ReturnsUnauthorized()
    {
        var user = CreateTestUser();
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id, isExpired: true);

        var result = await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, "RECOVERY-01", false);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.TwoFactor.ChallengeNotFound, result.Error);
    }

    [Fact]
    public async Task CompleteTwoFactorRecoveryLogin_UsedChallenge_ReturnsUnauthorized()
    {
        var user = CreateTestUser();
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id, isUsed: true);

        var result = await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, "RECOVERY-01", false);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.TwoFactor.ChallengeNotFound, result.Error);
    }

    [Fact]
    public async Task CompleteTwoFactorRecoveryLogin_LockedChallenge_ReturnsChallengeLocked()
    {
        var user = CreateTestUser();
        var challengeToken = await SeedTwoFactorChallengeAsync(user.Id, failedAttempts: 5);

        var result = await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, "RECOVERY-01", false);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.TwoFactor.ChallengeLocked, result.Error);
    }

    [Fact]
    public async Task CompleteTwoFactorRecoveryLogin_UserNotFound_ReturnsUnauthorized()
    {
        var userId = Guid.NewGuid();
        var challengeToken = await SeedTwoFactorChallengeAsync(userId);
        _userManager.FindByIdAsync(userId.ToString()).Returns((ApplicationUser?)null);

        var result = await _sut.CompleteTwoFactorRecoveryLoginAsync(challengeToken, "RECOVERY-01", false);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.UserNotFound, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
        AssertSingleTwoFactorFailure("recovery_code", "user_not_found");
    }

    #endregion

    #region Register_SendsVerificationEmail

    [Fact]
    public async Task Register_Success_SendsVerificationEmail()
    {
        var input = new RegisterInput("test@example.com", "Password1!", null, null, null);
        _userManager.CreateAsync(Arg.Any<ApplicationUser>(), "Password1!")
            .Returns(callInfo =>
            {
                callInfo.Arg<ApplicationUser>().Id = Guid.NewGuid();
                return IdentityResult.Success;
            });
        _userManager.GenerateEmailConfirmationTokenAsync(Arg.Any<ApplicationUser>())
            .Returns("confirm-token");

        await _sut.Register(input);

        await _templatedEmailSender.Received(1).SendSafeAsync(
            "verify-email",
            Arg.Any<VerifyEmailModel>(),
            "test@example.com",
            Arg.Any<CancellationToken>());
    }

    #endregion

    /// <summary>
    /// When armed, fails the next save that carries a modified <see cref="EmailToken"/>, then disarms itself.
    /// </summary>
    private sealed class FailNextEmailTokenSaveInterceptor : SaveChangesInterceptor
    {
        /// <summary>Gets or sets whether the next email token save should fail.</summary>
        public bool Armed { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed && eventData.Context is { } context
                && context.ChangeTracker.Entries<EmailToken>().Any(e => e.State == EntityState.Modified))
            {
                Armed = false;
                throw new InvalidOperationException("simulated email token save failure");
            }

            return ValueTask.FromResult(result);
        }
    }
}
