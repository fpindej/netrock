using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Caching.Constants;
using MyProject.Application.Cookies;
using MyProject.Application.Cookies.Constants;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Authentication;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Component.Tests.Services.ExternalProviders;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Authentication.Services.ExternalProviders;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

public class ExternalAuthServiceTests : IDisposable
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly FakeTimeProvider _timeProvider;
    private readonly IUserContext _userContext;
    private readonly IAuditService _auditService;
    private readonly HybridCache _hybridCache;
    private readonly ICookieService _cookieService;
    private readonly string _databaseName = Guid.NewGuid().ToString();
    private readonly InMemoryDatabaseRoot _databaseRoot = new();
    private readonly MyProjectDbContext _dbContext;
    private readonly IExternalAuthProvider _googleProvider;
    private readonly IProviderConfigService _providerConfigService;
    private readonly ITokenSessionService _tokenSessionService;
    private readonly IOptions<ExternalAuthOptions> _externalOptions;
    private readonly ExternalAuthService _sut;

    private static readonly DateTimeOffset FixedTime = new(2025, 6, 15, 12, 0, 0, TimeSpan.Zero);

    public ExternalAuthServiceTests()
    {
        _userManager = IdentityMockHelpers.CreateMockUserManager();
        _timeProvider = new FakeTimeProvider(FixedTime);
        _userContext = Substitute.For<IUserContext>();
        _auditService = Substitute.For<IAuditService>();
        _hybridCache = Substitute.For<HybridCache>();
        _cookieService = Substitute.For<ICookieService>();
        _dbContext = TestDbContextFactory.Create(_databaseName, _databaseRoot);

        _googleProvider = Substitute.For<IExternalAuthProvider>();
        _googleProvider.Name.Returns("Google");
        _googleProvider.DisplayName.Returns("Google");

        _providerConfigService = Substitute.For<IProviderConfigService>();
        _providerConfigService.GetCredentialsAsync("Google", Arg.Any<CancellationToken>())
            .Returns(new ProviderCredentialsOutput("google-client-id", "google-client-secret"));

        _externalOptions = Options.Create(new ExternalAuthOptions
        {
            AllowedRedirectUris = ["https://example.com/oauth/callback"],
            StateLifetime = TimeSpan.FromMinutes(10)
        });

        _tokenSessionService = Substitute.For<ITokenSessionService>();
        _tokenSessionService
            // An external sign-in never supplies verified sign-in proof: any proof gets no tokens.
            .GenerateTokensAsync(Arg.Any<ApplicationUser>(), Arg.Any<bool>(), Arg.Any<bool>(),
                Arg.Is<DateTimeOffset?>(proof => proof == null))
            .Returns(new AuthenticationOutput("test-access-token", "test-refresh-token"));

        _sut = CreateSut(_googleProvider);
    }

    private ExternalAuthService CreateSut(IExternalAuthProvider provider, MyProjectDbContext? dbContext = null) => new(
        _userManager,
        _timeProvider,
        _userContext,
        _auditService,
        _hybridCache,
        _tokenSessionService,
        _cookieService,
        _externalOptions,
        [provider],
        _providerConfigService,
        Substitute.For<ILogger<ExternalAuthService>>(),
        dbContext ?? _dbContext,
        new RoleAuthorityResolver(dbContext ?? _dbContext));

    public void Dispose()
    {
        _dbContext.Dispose();
        _userManager.Dispose();
    }

    private ApplicationUser CreateTestUser(Guid? id = null, string? email = null, bool emailConfirmed = true) => new()
    {
        Id = id ?? Guid.NewGuid(),
        UserName = email ?? "test@example.com",
        Email = email ?? "test@example.com",
        EmailConfirmed = emailConfirmed
    };

    private async Task<string> SeedStateAsync(
        string provider = "Google",
        string redirectUri = "https://example.com/oauth/callback",
        Guid? userId = null,
        bool isUsed = false,
        bool isExpired = false)
    {
        var plainToken = "test-state-" + Guid.NewGuid().ToString("N");
        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;

        _dbContext.ExternalAuthStates.Add(new ExternalAuthState
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256(plainToken),
            Provider = provider,
            RedirectUri = redirectUri,
            UserId = userId,
            CreatedAt = utcNow,
            ExpiresAt = isExpired ? utcNow.AddMinutes(-1) : utcNow.AddMinutes(10),
            IsUsed = isUsed
        });

        await _dbContext.SaveChangesAsync();
        return plainToken;
    }

    #region Audit after a saved change

    [Fact]
    public async Task UnlinkProvider_CacheEvictionThrows_StillAudits()
    {
        var user = SetupSignedInUser();
        _userManager.GetLoginsAsync(user).Returns([new UserLoginInfo("Google", "google-key", "Google")]);
        _userManager.HasPasswordAsync(user).Returns(true);
        _userManager.RemoveLoginAsync(user, "Google", "google-key").Returns(IdentityResult.Success);
        FailUserCacheEviction(user.Id);
        using var request = new CancellationTokenSource();

        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.UnlinkProviderAsync("Google", request.Token));

        await AssertAuditedWithoutTheRequestToken(AuditActions.ExternalAccountUnlinked, user.Id);
    }

    [Fact]
    public async Task SetPassword_CacheEvictionThrows_StillAudits()
    {
        var user = SetupSignedInUser();
        _userManager.AddPasswordAsync(user, "NewPassword1!").Returns(IdentityResult.Success);
        FailUserCacheEviction(user.Id);
        using var request = new CancellationTokenSource();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _sut.SetPasswordAsync(new SetPasswordInput("NewPassword1!"), request.Token));

        await AssertAuditedWithoutTheRequestToken(AuditActions.PasswordSet, user.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Callback_LinksAnAccountAndCacheEvictionThrows_StillAudits(bool signedIn)
    {
        var user = CreateTestUser();
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.FindByEmailAsync(user.Email!).Returns(user);
        _userManager.AddLoginAsync(user, Arg.Any<UserLoginInfo>()).Returns(IdentityResult.Success);
        FailUserCacheEviction(user.Id);
        using var request = new CancellationTokenSource();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunCallbackAsync(user.Email!, request.Token, signedIn ? user.Id : null));

        await AssertAuditedWithoutTheRequestToken(AuditActions.ExternalAccountLinked, user.Id);
    }

    [Fact]
    public async Task Callback_NewUserAndTokenGenerationThrows_StillAudits()
    {
        _userManager.CreateAsync(Arg.Any<ApplicationUser>()).Returns(IdentityResult.Success);
        _userManager.AddLoginAsync(Arg.Any<ApplicationUser>(), Arg.Any<UserLoginInfo>()).Returns(IdentityResult.Success);
        _tokenSessionService.GenerateTokensAsync(Arg.Any<ApplicationUser>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<DateTimeOffset?>())
            .Returns<AuthenticationOutput?>(_ => throw new InvalidOperationException("simulated token failure"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunCallbackAsync("new@example.com", CancellationToken.None));

        await _auditService.Received(1).LogAsync(AuditActions.ExternalAccountCreated, Arg.Any<Guid?>(),
            Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<string?>(), CancellationToken.None);
    }

    [Fact]
    public async Task Callback_AutoLinks_SignsInAndAuditsWithoutTheRequestToken()
    {
        var user = CreateTestUser();
        _userManager.FindByEmailAsync(user.Email!).Returns(user);
        _userManager.AddLoginAsync(user, Arg.Any<UserLoginInfo>()).Returns(IdentityResult.Success);
        using var request = new CancellationTokenSource();

        var result = await RunCallbackAsync(user.Email!, request.Token);

        Assert.True(result.IsSuccess);
        await AssertTokensIssued(user);
        await AssertAuditedWithoutTheRequestToken(AuditActions.ExternalAccountLinked, user.Id);
        await AssertAuditedWithoutTheRequestToken(AuditActions.ExternalLoginSuccess, user.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Callback_LinkedUserSignsIn_AuditsWithoutTheRequestToken(bool locked)
    {
        var user = CreateTestUser();
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.IsLockedOutAsync(user).Returns(locked);
        _dbContext.Set<IdentityUserLogin<Guid>>().Add(new IdentityUserLogin<Guid>
        {
            LoginProvider = "Google",
            ProviderKey = "google-key",
            UserId = user.Id
        });
        using var request = new CancellationTokenSource();

        var result = await RunCallbackAsync(user.Email!, request.Token);

        Assert.Equal(!locked, result.IsSuccess);
        if (!locked)
        {
            await AssertTokensIssued(user);
        }

        await AssertAuditedWithoutTheRequestToken(
            locked ? AuditActions.ExternalLoginFailure : AuditActions.ExternalLoginSuccess, user.Id);
    }

    [Theory]
    [InlineData("provider_email_not_verified")]
    [InlineData("email_not_verified")]
    [InlineData("account_locked")]
    [InlineData(ExternalAuthService.SignedInLinkRequiredReason)]
    public async Task Callback_Rejected_AuditsWithoutTheRequestToken(string reason)
    {
        var user = CreateTestUser(emailConfirmed: reason != "email_not_verified");
        user.TwoFactorEnabled = reason == ExternalAuthService.SignedInLinkRequiredReason;
        _userManager.FindByEmailAsync(user.Email!).Returns(user);
        _userManager.IsLockedOutAsync(user).Returns(reason == "account_locked");
        using var request = new CancellationTokenSource();

        var result = await RunCallbackAsync(user.Email!, request.Token,
            providerEmailVerified: reason != "provider_email_not_verified");

        Assert.True(result.IsFailure);
        await AssertAuditedWithoutTheRequestToken(AuditActions.ExternalLoginFailure,
            reason == "provider_email_not_verified" ? null : user.Id);
    }

    [Theory]
    [InlineData("linked")]
    [InlineData("auto-linked")]
    [InlineData("new")]
    public async Task Callback_AccountChangedDuringSignIn_IsRejectedAndAudited(string account)
    {
        var user = CreateTestUser();
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.FindByEmailAsync(user.Email!).Returns(account == "auto-linked" ? user : null);
        _userManager.CreateAsync(Arg.Any<ApplicationUser>()).Returns(IdentityResult.Success);
        _userManager.AddLoginAsync(Arg.Any<ApplicationUser>(), Arg.Any<UserLoginInfo>()).Returns(IdentityResult.Success);
        if (account == "linked")
        {
            _dbContext.Set<IdentityUserLogin<Guid>>().Add(new IdentityUserLogin<Guid>
            {
                LoginProvider = "Google",
                ProviderKey = "google-key",
                UserId = user.Id
            });
        }

        _tokenSessionService.GenerateTokensAsync(Arg.Any<ApplicationUser>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<DateTimeOffset?>())
            .Returns((AuthenticationOutput?)null);

        var result = await RunCallbackAsync(user.Email!, CancellationToken.None);

        Assert.Equal(ErrorMessages.ExternalAuth.StateExpired, result.Error);
        await _auditService.Received(1).LogAsync(AuditActions.ExternalLoginFailure, Arg.Any<Guid?>(),
            Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Is<string?>(metadata => metadata!.Contains("account_changed")),
            CancellationToken.None);
        await _auditService.DidNotReceive().LogAsync(AuditActions.ExternalLoginSuccess, Arg.Any<Guid?>(),
            Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    private async Task<Result<ExternalCallbackOutput>> RunCallbackAsync(string email, CancellationToken requestToken,
        Guid? signedInUserId = null, bool providerEmailVerified = true)
    {
        var stateToken = await SeedStateAsync(userId: signedInUserId);
        SetupStateCookie(stateToken);
        _userContext.UserId.Returns(signedInUserId);
        _googleProvider.ExchangeCodeAsync(
                Arg.Any<ProviderCredentials>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ExternalUserInfo("google-key", email, providerEmailVerified, "Jane", "Doe"));

        return await _sut.HandleCallbackAsync(new ExternalCallbackInput("code", stateToken), false, requestToken);
    }

    private ApplicationUser SetupSignedInUser()
    {
        var user = CreateTestUser();
        _userContext.UserId.Returns(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        return user;
    }

    private void FailUserCacheEviction(Guid userId) =>
        _hybridCache.RemoveAsync(CacheKeys.User(userId), Arg.Any<CancellationToken>())
            .Returns(_ => throw new InvalidOperationException("simulated cache failure"));

    private Task AssertTokensIssued(ApplicationUser user) =>
        _tokenSessionService.Received(1).GenerateTokensAsync(user, false, false, null);

    private Task AssertAuditedWithoutTheRequestToken(string action, Guid? userId) =>
        _auditService.Received(1).LogAsync(action, userId, Arg.Any<string?>(), Arg.Any<Guid?>(),
            Arg.Any<string?>(), CancellationToken.None);

    #endregion

    // ────────── CreateChallengeAsync ──────────

    #region CreateChallenge

    [Fact]
    public async Task CreateChallenge_ValidInput_CreatesStateAndReturnsUrl()
    {
        _googleProvider.BuildAuthorizationUrl(Arg.Any<ProviderCredentials>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>())
            .Returns("https://accounts.google.com/o/oauth2/v2/auth?state=abc");

        var input = new ExternalChallengeInput("Google", "https://example.com/oauth/callback");
        var result = await _sut.CreateChallengeAsync(input, false, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.StartsWith("https://accounts.google.com", result.Value.AuthorizationUrl);

        var stateCount = await _dbContext.ExternalAuthStates.CountAsync();
        Assert.Equal(1, stateCount);
    }

    [Fact]
    public async Task CreateChallenge_InvalidRedirectUri_ReturnsValidationError()
    {
        var input = new ExternalChallengeInput("Google", "https://evil.com/callback");
        var result = await _sut.CreateChallengeAsync(input, false, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.InvalidRedirectUri, result.Error);
    }

    [Fact]
    public async Task CreateChallenge_UnknownProvider_ReturnsValidationError()
    {
        var input = new ExternalChallengeInput("Unknown", "https://example.com/oauth/callback");
        var result = await _sut.CreateChallengeAsync(input, false, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.ProviderNotConfigured, result.Error);
    }

    [Fact]
    public async Task CreateChallenge_AuthenticatedUser_StoresUserIdInState()
    {
        var userId = Guid.NewGuid();
        _userContext.UserId.Returns(userId);
        _googleProvider.BuildAuthorizationUrl(Arg.Any<ProviderCredentials>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>())
            .Returns("https://accounts.google.com/auth");

        var input = new ExternalChallengeInput("Google", "https://example.com/oauth/callback");
        await _sut.CreateChallengeAsync(input, false, CancellationToken.None);

        var state = await _dbContext.ExternalAuthStates.SingleAsync();
        Assert.Equal(userId, state.UserId);
    }

    [Fact]
    public async Task CreateChallenge_WithCookies_SetsStateHashCookieWithoutExpiry()
    {
        var input = new ExternalChallengeInput("Google", "https://example.com/oauth/callback");
        await _sut.CreateChallengeAsync(input, true, CancellationToken.None);

        var state = await _dbContext.ExternalAuthStates.SingleAsync();
        _cookieService.Received(1).SetSecureCookie(CookieNames.ExternalAuthState, state.Token, null);
    }

    [Fact]
    public async Task CreateChallenge_WithoutCookies_SetsNoCookie()
    {
        var input = new ExternalChallengeInput("Google", "https://example.com/oauth/callback");
        await _sut.CreateChallengeAsync(input, false, CancellationToken.None);

        _cookieService.DidNotReceiveWithAnyArgs().SetSecureCookie(default!, default!);
    }

    #endregion

    // ────────── HandleCallbackAsync - State Validation ──────────

    #region StateValidation

    [Fact]
    public async Task HandleCallback_InvalidState_ReturnsError()
    {
        var input = new ExternalCallbackInput("code", "nonexistent-state");
        var result = await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.InvalidState, result.Error);
    }

    [Fact]
    public async Task HandleCallback_UsedState_ReturnsError()
    {
        var stateToken = await SeedStateAsync(isUsed: true);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.InvalidState, result.Error);
    }

    [Fact]
    public async Task HandleCallback_ExpiredState_ReturnsError()
    {
        var stateToken = await SeedStateAsync(isExpired: true);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.StateExpired, result.Error);
    }

    [Fact]
    public async Task HandleCallback_ValidState_MarksAsUsed()
    {
        var stateToken = await SeedStateAsync();
        SetupProviderExchange();
        SetupNewUserCreation();

        var input = new ExternalCallbackInput("code", stateToken);
        await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        var state = await _dbContext.ExternalAuthStates.SingleAsync();
        Assert.True(state.IsUsed);
    }

    [Fact]
    public async Task HandleCallback_StateConsumedConcurrently_OnlyOneExchangesTheCode()
    {
        var stateToken = await SeedStateAsync();
        SetupProviderExchange();
        SetupNewUserCreation();
        var input = new ExternalCallbackInput("code", stateToken);

        // The other callback runs to completion after this one read the unused state, before it saves its claim
        Result<ExternalCallbackOutput>? winner = null;
        await using var losingContext = CreateContextWithStateClaimHook(async () =>
            winner = await _sut.HandleCallbackAsync(input, false, CancellationToken.None));

        var loser = await CreateSut(_googleProvider, losingContext)
            .HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.NotNull(winner);
        Assert.True(winner.IsSuccess);
        Assert.False(loser.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.InvalidState, loser.Error);
        Assert.Equal(ErrorType.Validation, loser.ErrorType);
        await _googleProvider.ReceivedWithAnyArgs(1).ExchangeCodeAsync(default!, default!, default!, default);
        Assert.False(losingContext.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task HandleCallback_StateDeletedConcurrently_ReturnsInvalidStateBeforeExchange()
    {
        var stateToken = await SeedStateAsync();
        SetupProviderExchange();
        await using var context = CreateContextWithStateClaimHook(async () =>
        {
            _dbContext.ExternalAuthStates.Remove(await _dbContext.ExternalAuthStates.SingleAsync());
            await _dbContext.SaveChangesAsync();
        });

        var result = await CreateSut(_googleProvider, context)
            .HandleCallbackAsync(new ExternalCallbackInput("code", stateToken), false, CancellationToken.None);

        await AssertRejectedBeforeExchangeAsync(result);
    }

    [Fact]
    public async Task HandleCallback_UnrelatedConcurrencyConflict_Propagates()
    {
        var stateToken = await SeedStateAsync();
        SetupProviderExchange();
        var conflict = new DbUpdateConcurrencyException("Simulated conflict that does not involve the state.");
        await using var context = CreateContextWithStateClaimHook(() => throw conflict);

        var thrown = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            CreateSut(_googleProvider, context)
                .HandleCallbackAsync(new ExternalCallbackInput("code", stateToken), false, CancellationToken.None));

        Assert.Same(conflict, thrown);
        await _googleProvider.DidNotReceiveWithAnyArgs().ExchangeCodeAsync(default!, default!, default!, default);
    }

    #endregion

    // ────────── HandleCallbackAsync - State Binding ──────────

    #region StateBinding

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandleCallback_AnonymousState_SignedInCaller_IsRejectedAsync(bool useCookies)
    {
        var victim = CreateTestUser();
        var stateToken = await SeedStateAsync();
        SetupStateCookie(stateToken);
        SetupProviderExchange();
        SetupLinkTarget(victim);
        _userContext.UserId.Returns(victim.Id);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, useCookies, CancellationToken.None);

        await AssertRejectedBeforeExchangeAsync(result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandleCallback_LinkState_DifferentUser_IsRejectedAsync(bool useCookies)
    {
        var initiator = CreateTestUser();
        var stateToken = await SeedStateAsync(userId: initiator.Id);
        SetupStateCookie(stateToken);
        SetupProviderExchange();
        SetupLinkTarget(initiator);
        _userContext.UserId.Returns(Guid.NewGuid());

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, useCookies, CancellationToken.None);

        await AssertRejectedBeforeExchangeAsync(result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandleCallback_LinkState_AnonymousCaller_IsRejectedAsync(bool useCookies)
    {
        var initiator = CreateTestUser();
        var stateToken = await SeedStateAsync(userId: initiator.Id);
        if (useCookies)
        {
            SetupStateCookie(stateToken);
        }

        SetupProviderExchange();
        SetupLinkTarget(initiator);
        _userContext.UserId.Returns((Guid?)null);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, useCookies, CancellationToken.None);

        await AssertRejectedBeforeExchangeAsync(result);
    }

    [Fact]
    public async Task HandleCallback_LinkState_SameUser_WithMatchingCookie_LinksAsync()
    {
        var initiator = CreateTestUser();
        var stateToken = await SeedStateAsync(userId: initiator.Id);
        SetupStateCookie(stateToken);
        SetupProviderExchange();
        SetupLinkTarget(initiator);
        _userContext.UserId.Returns(initiator.Id);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, true, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.True(result.Value.IsLinkOnly);
        Assert.Null(result.Value.Tokens);
        await _userManager.Received(1).AddLoginAsync(initiator, Arg.Any<UserLoginInfo>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("other-state")]
    public async Task HandleCallback_CookieMissingOrMismatched_KeepsStateAndCookieAsync(string? cookieState)
    {
        var stateToken = await SeedStateAsync();
        _cookieService.GetCookie(CookieNames.ExternalAuthState)
            .Returns(string.IsNullOrEmpty(cookieState) ? cookieState : HashHelper.Sha256(cookieState));
        SetupProviderExchange();

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, true, CancellationToken.None);

        await AssertRejectedBeforeExchangeAsync(result);
        Assert.False((await _dbContext.ExternalAuthStates.SingleAsync()).IsUsed);
        _cookieService.DidNotReceiveWithAnyArgs().DeleteCookie(default!);
    }

    [Fact]
    public async Task HandleCallback_MatchingCookie_SignsInAndDeletesCookieAsync()
    {
        var stateToken = await SeedStateAsync();
        SetupStateCookie(stateToken);
        SetupProviderExchange();
        SetupNewUserCreation();

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, true, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Value.Tokens);
        _cookieService.Received(1).DeleteCookie(CookieNames.ExternalAuthState);
    }

    [Fact]
    public async Task HandleCallback_ExpiredState_MatchingCookie_ReturnsStateExpiredAsync()
    {
        var stateToken = await SeedStateAsync(isExpired: true);
        SetupStateCookie(stateToken);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, true, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.StateExpired, result.Error);
    }

    #endregion

    // ────────── HandleCallbackAsync - Code Exchange Failure ──────────

    #region CodeExchangeFailure

    [Fact]
    public async Task HandleCallback_CodeExchangeFails_ReturnsError()
    {
        var stateToken = await SeedStateAsync();
        _googleProvider.ExchangeCodeAsync(
                Arg.Any<ProviderCredentials>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<ExternalUserInfo>(_ => throw new HttpRequestException("Provider unreachable"));

        var input = new ExternalCallbackInput("bad-code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.CodeExchangeFailed, result.Error);
    }

    #endregion

    // ────────── HandleCallbackAsync - Existing Link ──────────

    #region ExistingLink

    [Fact]
    public async Task HandleCallback_ExistingLink_NoSession_LogsIn()
    {
        var user = CreateTestUser();
        var stateToken = await SeedStateAsync();
        SetupProviderExchange("google-123");
        SeedUserLogin(user, "Google", "google-123");

        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userContext.UserId.Returns((Guid?)null);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Value.Tokens);
        Assert.False(result.Value.IsNewUser);
        Assert.False(result.Value.IsLinkOnly);
    }

    [Fact]
    public async Task HandleCallback_ExistingLink_ProviderEmailUnverified_LogsInByProviderKey()
    {
        var user = CreateTestUser();
        SeedUserLogin(user, "Google", "google-123");
        var stateToken = await SeedStateAsync();
        SetupProviderExchange("google-123", email: "changed@example.com", emailVerified: false);

        _userContext.UserId.Returns((Guid?)null);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Value.Tokens);
        await _userManager.DidNotReceive().FindByEmailAsync(Arg.Any<string>());
    }

    [Fact]
    public async Task HandleCallback_ExistingLink_SameUser_ReturnsLinkOnly()
    {
        var user = CreateTestUser();
        var stateToken = await SeedStateAsync(userId: user.Id);
        SetupProviderExchange("google-123");
        SeedUserLogin(user, "Google", "google-123");

        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userContext.UserId.Returns(user.Id);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.True(result.Value.IsLinkOnly);
        Assert.Null(result.Value.Tokens);
    }

    [Fact]
    public async Task HandleCallback_ExistingLink_NoSession_LockedOut_ReturnsError()
    {
        var user = CreateTestUser();
        var stateToken = await SeedStateAsync();
        SetupProviderExchange("google-123");
        SeedUserLogin(user, "Google", "google-123");

        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.IsLockedOutAsync(user).Returns(true);
        _userContext.UserId.Returns((Guid?)null);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.Auth.LoginAccountLocked, result.Error);
    }

    [Fact]
    public async Task HandleCallback_ExistingLink_DifferentUser_ReturnsError()
    {
        var linkedUser = CreateTestUser();
        var currentUserId = Guid.NewGuid();
        var stateToken = await SeedStateAsync(userId: currentUserId);
        SetupProviderExchange("google-123");
        SeedUserLogin(linkedUser, "Google", "google-123");

        _userManager.FindByIdAsync(linkedUser.Id.ToString()).Returns(linkedUser);
        _userContext.UserId.Returns(currentUserId);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.AlreadyLinkedToOtherUser, result.Error);
    }

    #endregion

    // ────────── HandleCallbackAsync - No Existing Link (Authenticated) ──────────

    #region LinkToAuthenticated

    [Fact]
    public async Task HandleCallback_Authenticated_LinksProvider()
    {
        var user = CreateTestUser();
        var stateToken = await SeedStateAsync(userId: user.Id);
        SetupProviderExchange();

        _userContext.UserId.Returns(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.AddLoginAsync(user, Arg.Any<UserLoginInfo>())
            .Returns(IdentityResult.Success);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.True(result.Value.IsLinkOnly);
        await _auditService.Received(1).LogAsync(
            AuditActions.ExternalAccountLinked,
            user.Id,
            Arg.Any<string?>(),
            Arg.Any<Guid?>(),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleCallback_Authenticated_UserNotFound_ReturnsUnauthorized()
    {
        var userId = Guid.NewGuid();
        var stateToken = await SeedStateAsync(userId: userId);
        _userContext.UserId.Returns(userId);
        SetupProviderExchange();

        _userManager.FindByIdAsync(userId.ToString()).Returns((ApplicationUser?)null);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.Auth.UserNotFound, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
        await _userManager.DidNotReceive().AddLoginAsync(Arg.Any<ApplicationUser>(), Arg.Any<UserLoginInfo>());
    }

    [Fact]
    public async Task HandleCallback_Authenticated_LinksProvider_InvalidatesCacheAsync()
    {
        var user = CreateTestUser();
        var stateToken = await SeedStateAsync(userId: user.Id);
        SetupProviderExchange();

        _userContext.UserId.Returns(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.AddLoginAsync(user, Arg.Any<UserLoginInfo>())
            .Returns(IdentityResult.Success);

        var input = new ExternalCallbackInput("code", stateToken);
        await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        await _hybridCache.Received(1).RemoveAsync(CacheKeys.User(user.Id), Arg.Any<CancellationToken>());
    }

    #endregion

    // ────────── HandleCallbackAsync - Accounts That Require a Signed-In Link ──────────

    #region SignedInLinkRequired

    public enum ProtectedAccount
    {
        TwoFactor,
        Operator,
        DelegatedPlatformRole,
        PlatformRoleWithoutPermissions
    }

    private ApplicationUser CreateProtectedUser(ProtectedAccount protection)
    {
        var user = CreateTestUser(email: "protected@example.com", emailConfirmed: true);
        switch (protection)
        {
            case ProtectedAccount.TwoFactor:
                user.TwoFactorEnabled = true;
                break;
            case ProtectedAccount.Operator:
                TestRoles.SeedAssigned(_dbContext, user.Id, AppRoles.Superuser);
                break;
            case ProtectedAccount.DelegatedPlatformRole:
                TestRoles.SeedPlatformAssigned(_dbContext, user.Id, "Support", AppPermissions.PlatformUsers.View);
                break;
            case ProtectedAccount.PlatformRoleWithoutPermissions:
                TestRoles.SeedPlatformAssigned(_dbContext, user.Id, "Empty");
                break;
        }

        return user;
    }

    [Theory]
    [InlineData(ProtectedAccount.TwoFactor, false)]
    [InlineData(ProtectedAccount.Operator, false)]
    [InlineData(ProtectedAccount.DelegatedPlatformRole, false)]
    [InlineData(ProtectedAccount.PlatformRoleWithoutPermissions, false)]
    [InlineData(ProtectedAccount.TwoFactor, true)]
    [InlineData(ProtectedAccount.Operator, true)]
    public async Task HandleCallback_Unauthenticated_ProtectedAccountMatchedByEmail_IsNotLinkedOrSignedIn(
        ProtectedAccount protection, bool locked)
    {
        var user = CreateProtectedUser(protection);
        var invitedAt = DateTime.UnixEpoch;
        user.InvitedAt = invitedAt;
        _userManager.FindByEmailAsync(user.Email!).Returns(user);
        _userManager.IsLockedOutAsync(user).Returns(locked);
        _userManager.AddLoginAsync(Arg.Any<ApplicationUser>(), Arg.Any<UserLoginInfo>())
            .Returns(IdentityResult.Success);

        var result = await RunCallbackAsync(user.Email!, CancellationToken.None);

        // The same generic answer as an unverified email, whether or not the account is locked
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.ExternalAuth.EmailNotVerified, result.Error);
        Assert.Equal(ErrorType.Validation, result.ErrorType);
        Assert.Equal(invitedAt, user.InvitedAt);
        Assert.Empty(_dbContext.Set<IdentityUserLogin<Guid>>());
        await _userManager.DidNotReceive().AddLoginAsync(Arg.Any<ApplicationUser>(), Arg.Any<UserLoginInfo>());
        await _userManager.DidNotReceive().CreateAsync(Arg.Any<ApplicationUser>());
        await _tokenSessionService.DidNotReceive().GenerateTokensAsync(
            Arg.Any<ApplicationUser>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<DateTimeOffset?>());
        await _hybridCache.DidNotReceive().RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _auditService.Received(1).LogAsync(AuditActions.ExternalLoginFailure, user.Id, Arg.Any<string?>(),
            Arg.Any<Guid?>(), Arg.Is<string?>(m => m!.Contains(ExternalAuthService.SignedInLinkRequiredReason)),
            CancellationToken.None);
        await _auditService.DidNotReceive().LogAsync(AuditActions.ExternalAccountLinked, Arg.Any<Guid?>(),
            Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleCallback_Unauthenticated_TenantRoleHolderMatchedByEmail_StillAutoLinks()
    {
        var user = CreateTestUser(emailConfirmed: true);
        TestRoles.SeedAssigned(_dbContext, user.Id, AppRoles.Admin, AppPermissions.Users.Manage);
        _userManager.FindByEmailAsync(user.Email!).Returns(user);
        _userManager.AddLoginAsync(user, Arg.Any<UserLoginInfo>()).Returns(IdentityResult.Success);

        var result = await RunCallbackAsync(user.Email!, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Value.Tokens);
        await _userManager.Received(1).AddLoginAsync(user, Arg.Any<UserLoginInfo>());
    }

    [Theory]
    [InlineData(ProtectedAccount.TwoFactor)]
    [InlineData(ProtectedAccount.Operator)]
    [InlineData(ProtectedAccount.DelegatedPlatformRole)]
    public async Task HandleCallback_ExistingLink_ProtectedAccount_SignsInByProviderKey(ProtectedAccount protection)
    {
        var user = CreateProtectedUser(protection);
        SeedUserLogin(user, "Google", "google-key");

        var result = await RunCallbackAsync(user.Email!, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.False(result.Value.IsLinkOnly);
        await AssertTokensIssued(user);
        await _userManager.DidNotReceive().FindByEmailAsync(Arg.Any<string>());
    }

    [Theory]
    [InlineData(ProtectedAccount.TwoFactor)]
    [InlineData(ProtectedAccount.Operator)]
    [InlineData(ProtectedAccount.DelegatedPlatformRole)]
    public async Task HandleCallback_Authenticated_ProtectedAccount_LinksFromSettings(ProtectedAccount protection)
    {
        var user = CreateProtectedUser(protection);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.AddLoginAsync(user, Arg.Any<UserLoginInfo>()).Returns(IdentityResult.Success);

        var result = await RunCallbackAsync(user.Email!, CancellationToken.None, signedInUserId: user.Id);

        Assert.True(result.IsSuccess);
        Assert.True(result.Value.IsLinkOnly);
        Assert.Null(result.Value.Tokens);
        await _userManager.Received(1).AddLoginAsync(user, Arg.Any<UserLoginInfo>());
    }

    #endregion

    // ────────── HandleCallbackAsync - No Existing Link (Unauthenticated) ──────────

    #region UnauthenticatedFlow

    [Fact]
    public async Task HandleCallback_Unauthenticated_ExistingUserVerifiedEmail_AutoLinks()
    {
        var user = CreateTestUser(emailConfirmed: true);
        user.InvitedAt = DateTime.UnixEpoch;
        var stateToken = await SeedStateAsync();
        SetupProviderExchange(email: user.Email!);

        _userContext.UserId.Returns((Guid?)null);
        _userManager.FindByEmailAsync(user.Email!).Returns(user);
        _userManager.AddLoginAsync(user, Arg.Any<UserLoginInfo>())
            .Returns(IdentityResult.Success);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Null(user.InvitedAt);
        Assert.False(result.Value.IsNewUser);
        Assert.NotNull(result.Value.Tokens);
    }

    [Fact]
    public async Task HandleCallback_Unauthenticated_ProviderEmailNotVerified_ExistingUser_ReturnsErrorBeforeLookup()
    {
        var user = CreateTestUser(emailConfirmed: true);
        var stateToken = await SeedStateAsync();
        SetupProviderExchange(email: user.Email!, emailVerified: false);

        _userContext.UserId.Returns((Guid?)null);
        _userManager.FindByEmailAsync(user.Email!).Returns(user);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.EmailNotVerified, result.Error);
        Assert.Equal(ErrorType.Validation, result.ErrorType);
        await _userManager.DidNotReceive().FindByEmailAsync(Arg.Any<string>());
        await _userManager.DidNotReceive().AddLoginAsync(Arg.Any<ApplicationUser>(), Arg.Any<UserLoginInfo>());
        await _userManager.DidNotReceive().CreateAsync(Arg.Any<ApplicationUser>());
        await _tokenSessionService.DidNotReceive().GenerateTokensAsync(
            Arg.Any<ApplicationUser>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<DateTimeOffset?>());
    }

    [Fact]
    public async Task HandleCallback_Unauthenticated_ProviderEmailNotVerified_NoExistingUser_ReturnsSameErrorAndCreatesNoUser()
    {
        var stateToken = await SeedStateAsync();
        SetupProviderExchange(email: "new@example.com", emailVerified: false);
        SetupNewUserCreation();

        _userContext.UserId.Returns((Guid?)null);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.EmailNotVerified, result.Error);
        Assert.Equal(ErrorType.Validation, result.ErrorType);
        await _userManager.DidNotReceive().CreateAsync(Arg.Any<ApplicationUser>());
        await _userManager.DidNotReceive().AddLoginAsync(Arg.Any<ApplicationUser>(), Arg.Any<UserLoginInfo>());
        await _tokenSessionService.DidNotReceive().GenerateTokensAsync(
            Arg.Any<ApplicationUser>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<DateTimeOffset?>());
        await _auditService.Received(1).LogAsync(
            AuditActions.ExternalLoginFailure,
            userId: null,
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Is<string?>(m => m != null && m.Contains("provider_email_not_verified")),
            ct: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleCallback_Facebook_NoExistingUser_CreatesNoUser()
    {
        var sut = CreateFacebookSut(FacebookExchange("fb-user-123", "new@example.com"));
        var stateToken = await SeedStateAsync(provider: "Facebook");
        SetupNewUserCreation();

        _userContext.UserId.Returns((Guid?)null);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.EmailNotVerified, result.Error);
        await _userManager.DidNotReceive().CreateAsync(Arg.Any<ApplicationUser>());
    }

    [Fact]
    public async Task HandleCallback_Facebook_ExistingLink_SignsInDespiteUnverifiedEmail()
    {
        var user = CreateTestUser();
        SeedUserLogin(user, "Facebook", "fb-user-123");
        var sut = CreateFacebookSut(FacebookExchange("fb-user-123", user.Email!));
        var stateToken = await SeedStateAsync(provider: "Facebook");

        _userContext.UserId.Returns((Guid?)null);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Value.Tokens);
        Assert.False(result.Value.IsNewUser);
        Assert.False(result.Value.IsLinkOnly);
        await _userManager.DidNotReceive().FindByEmailAsync(Arg.Any<string>());
        await _userManager.DidNotReceive().CreateAsync(Arg.Any<ApplicationUser>());
    }

    [Fact]
    public async Task HandleCallback_Unauthenticated_MicrosoftMailWithoutEdov_DoesNotSignInOrLink()
    {
        var victim = CreateTestUser(email: "victim@example.com", emailConfirmed: true);
        var handler = new MockHttpMessageHandler()
            .WithJsonResponse(new
            {
                access_token = "attacker-access-token",
                id_token = MicrosoftAuthProviderTests.CreateIdToken(
                    new { oid = "attacker-oid", email = victim.Email })
            })
            .WithJsonResponse(new { id = "attacker-oid", mail = victim.Email });
        var sut = CreateMicrosoftSut(handler);
        var stateToken = await SeedStateAsync(provider: "Microsoft");

        _userContext.UserId.Returns((Guid?)null);
        _userManager.FindByEmailAsync(victim.Email!).Returns(victim);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.EmailNotVerified, result.Error);
        await _userManager.DidNotReceive().AddLoginAsync(Arg.Any<ApplicationUser>(), Arg.Any<UserLoginInfo>());
        await _tokenSessionService.DidNotReceive().GenerateTokensAsync(
            Arg.Any<ApplicationUser>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<DateTimeOffset?>());
    }

    [Fact]
    public async Task HandleCallback_Unauthenticated_AutoLink_LockedOut_ReturnsError()
    {
        var user = CreateTestUser(emailConfirmed: true);
        var stateToken = await SeedStateAsync();
        SetupProviderExchange(email: user.Email!);

        _userContext.UserId.Returns((Guid?)null);
        _userManager.FindByEmailAsync(user.Email!).Returns(user);
        _userManager.IsLockedOutAsync(user).Returns(true);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.Auth.LoginAccountLocked, result.Error);
    }

    [Fact]
    public async Task HandleCallback_Unauthenticated_AutoLink_InvalidatesCacheAsync()
    {
        var user = CreateTestUser(emailConfirmed: true);
        var stateToken = await SeedStateAsync();
        SetupProviderExchange(email: user.Email!);

        _userContext.UserId.Returns((Guid?)null);
        _userManager.FindByEmailAsync(user.Email!).Returns(user);
        _userManager.AddLoginAsync(user, Arg.Any<UserLoginInfo>())
            .Returns(IdentityResult.Success);

        var input = new ExternalCallbackInput("code", stateToken);
        await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        await _hybridCache.Received(1).RemoveAsync(CacheKeys.User(user.Id), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleCallback_Unauthenticated_ExistingUserUnverifiedEmail_ReturnsError()
    {
        var user = CreateTestUser(emailConfirmed: false);
        var stateToken = await SeedStateAsync();
        SetupProviderExchange(email: user.Email!);

        _userContext.UserId.Returns((Guid?)null);
        _userManager.FindByEmailAsync(user.Email!).Returns(user);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.EmailNotVerified, result.Error);
    }

    [Fact]
    public async Task HandleCallback_Unauthenticated_NoExistingUser_CreatesAccount()
    {
        var stateToken = await SeedStateAsync();
        SetupProviderExchange(email: "new@example.com");
        SetupNewUserCreation();

        _userContext.UserId.Returns((Guid?)null);
        _userManager.FindByEmailAsync("new@example.com").Returns((ApplicationUser?)null);

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.True(result.Value.IsNewUser);
        Assert.NotNull(result.Value.Tokens);
        await _userManager.Received(1).CreateAsync(Arg.Is<ApplicationUser>(u => u.EmailConfirmed));
        // A new account holds no global role by default
        await _userManager.DidNotReceive().AddToRoleAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
        await _userManager.DidNotReceive().AddToRolesAsync(Arg.Any<ApplicationUser>(), Arg.Any<IEnumerable<string>>());
        await _auditService.Received(1).LogAsync(
            AuditActions.ExternalAccountCreated,
            Arg.Any<Guid?>(),
            Arg.Any<string?>(),
            Arg.Any<Guid?>(),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleCallback_CreateUser_AddLoginFails_ReturnsProviderErrorWithoutSigningIn()
    {
        var stateToken = await SeedStateAsync();
        SetupProviderExchange(email: "new@example.com");

        _userContext.UserId.Returns((Guid?)null);
        _userManager.FindByEmailAsync("new@example.com").Returns((ApplicationUser?)null);
        _userManager.CreateAsync(Arg.Any<ApplicationUser>()).Returns(IdentityResult.Success);
        _userManager.AddLoginAsync(Arg.Any<ApplicationUser>(), Arg.Any<UserLoginInfo>())
            .Returns(IdentityResult.Failed(new IdentityError { Description = "Link failed" }));

        var input = new ExternalCallbackInput("code", stateToken);
        var result = await _sut.HandleCallbackAsync(input, false, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.ProviderError, result.Error);
        await AssertNotSignedInAsync();
    }

    private async Task AssertNotSignedInAsync()
    {
        await _tokenSessionService.DidNotReceiveWithAnyArgs().GenerateTokensAsync(default!, default, default, default);
        await _auditService.DidNotReceiveWithAnyArgs().LogAsync(default!);
    }

    #endregion

    // ────────── UnlinkProviderAsync ──────────

    #region Unlink

    [Fact]
    public async Task Unlink_ValidProvider_WithPassword_Succeeds()
    {
        var user = CreateTestUser();
        _userContext.UserId.Returns(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.GetLoginsAsync(user).Returns(
            [new UserLoginInfo("Google", "google-123", "Google")]);
        _userManager.HasPasswordAsync(user).Returns(true);
        _userManager.RemoveLoginAsync(user, "Google", "google-123").Returns(IdentityResult.Success);

        var result = await _sut.UnlinkProviderAsync("Google", CancellationToken.None);

        Assert.True(result.IsSuccess);
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.SecurityStamp(user.Id), CancellationToken.None);
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.User(user.Id), Arg.Any<CancellationToken>());
        await _auditService.Received(1).LogAsync(
            AuditActions.ExternalAccountUnlinked,
            user.Id,
            Arg.Any<string?>(),
            Arg.Any<Guid?>(),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unlink_LastAuthMethod_NoPassword_ReturnsError()
    {
        var user = CreateTestUser();
        _userContext.UserId.Returns(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.GetLoginsAsync(user).Returns(
            [new UserLoginInfo("Google", "google-123", "Google")]);
        _userManager.HasPasswordAsync(user).Returns(false);

        var result = await _sut.UnlinkProviderAsync("Google", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.CannotUnlinkLastMethod, result.Error);
    }

    [Fact]
    public async Task Unlink_MultipleProviders_NoPassword_Succeeds()
    {
        var user = CreateTestUser();
        _userContext.UserId.Returns(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.GetLoginsAsync(user).Returns(
        [
            new UserLoginInfo("Google", "google-123", "Google"),
            new UserLoginInfo("GitHub", "github-456", "GitHub")
        ]);
        _userManager.HasPasswordAsync(user).Returns(false);
        _userManager.RemoveLoginAsync(user, "Google", "google-123").Returns(IdentityResult.Success);

        var result = await _sut.UnlinkProviderAsync("Google", CancellationToken.None);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task Unlink_ProviderNotLinked_ReturnsError()
    {
        var user = CreateTestUser();
        _userContext.UserId.Returns(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.GetLoginsAsync(user).Returns([]);

        var result = await _sut.UnlinkProviderAsync("Google", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.ProviderNotLinked, result.Error);
    }

    [Fact]
    public async Task Unlink_UserNotFound_ReturnsUnauthorized()
    {
        var userId = Guid.NewGuid();
        _userContext.UserId.Returns(userId);
        _userManager.FindByIdAsync(userId.ToString()).Returns((ApplicationUser?)null);

        var result = await _sut.UnlinkProviderAsync("Google", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.Auth.UserNotFound, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task Unlink_NotAuthenticated_ReturnsError()
    {
        _userContext.UserId.Returns((Guid?)null);

        var result = await _sut.UnlinkProviderAsync("Google", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.Auth.NotAuthenticated, result.Error);
    }

    #endregion

    // ────────── SetPasswordAsync ──────────

    #region SetPassword

    [Fact]
    public async Task SetPassword_NoExistingPassword_Succeeds()
    {
        var user = CreateTestUser();
        _userContext.UserId.Returns(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.HasPasswordAsync(user).Returns(false);
        _userManager.AddPasswordAsync(user, "NewPassword1!").Returns(IdentityResult.Success);

        var input = new SetPasswordInput("NewPassword1!");
        var result = await _sut.SetPasswordAsync(input, CancellationToken.None);

        Assert.True(result.IsSuccess);
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.SecurityStamp(user.Id), CancellationToken.None);
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.User(user.Id), Arg.Any<CancellationToken>());
        await _auditService.Received(1).LogAsync(
            AuditActions.PasswordSet,
            user.Id,
            Arg.Any<string?>(),
            Arg.Any<Guid?>(),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetPassword_AlreadyHasPassword_ReturnsError()
    {
        var user = CreateTestUser();
        _userContext.UserId.Returns(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.HasPasswordAsync(user).Returns(true);

        var input = new SetPasswordInput("NewPassword1!");
        var result = await _sut.SetPasswordAsync(input, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.PasswordAlreadySet, result.Error);
    }

    [Fact]
    public async Task SetPassword_UserNotFound_ReturnsUnauthorized()
    {
        var userId = Guid.NewGuid();
        _userContext.UserId.Returns(userId);
        _userManager.FindByIdAsync(userId.ToString()).Returns((ApplicationUser?)null);

        var result = await _sut.SetPasswordAsync(new SetPasswordInput("NewPassword1!"), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.Auth.UserNotFound, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task SetPassword_NotAuthenticated_ReturnsError()
    {
        _userContext.UserId.Returns((Guid?)null);

        var input = new SetPasswordInput("NewPassword1!");
        var result = await _sut.SetPasswordAsync(input, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.Auth.NotAuthenticated, result.Error);
    }

    [Fact]
    public async Task SetPassword_AddPasswordFails_ReturnsError()
    {
        var user = CreateTestUser();
        _userContext.UserId.Returns(user.Id);
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.HasPasswordAsync(user).Returns(false);
        _userManager.AddPasswordAsync(user, Arg.Any<string>())
            .Returns(IdentityResult.Failed(new IdentityError { Description = "Too weak" }));

        var input = new SetPasswordInput("weak");
        var result = await _sut.SetPasswordAsync(input, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.PasswordSetFailed, result.Error);
    }

    #endregion

    // ────────── GetAvailableProviders ──────────

    #region GetAvailableProviders

    [Fact]
    public async Task GetAvailableProviders_ReturnsConfiguredProviders()
    {
        _providerConfigService.GetAllAsync(Arg.Any<CancellationToken>())
            .Returns([new ProviderConfigOutput("Google", "Google", true, "client-id", true, "database", null, null, "1")]);

        var providers = await _sut.GetAvailableProvidersAsync(CancellationToken.None);

        Assert.Single(providers);
        Assert.Equal("Google", providers[0].Name);
        Assert.Equal("Google", providers[0].DisplayName);
    }

    #endregion

    // ────────── GetLinkedProvidersAsync ──────────

    #region GetLinkedProviders

    [Fact]
    public async Task GetLinkedProviders_UserWithLogins_ReturnsProviderNames()
    {
        var user = CreateTestUser();
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.GetLoginsAsync(user).Returns(
        [
            new UserLoginInfo("Google", "google-123", "Google"),
            new UserLoginInfo("GitHub", "github-456", "GitHub")
        ]);

        var providers = await _sut.GetLinkedProvidersAsync(user.Id, CancellationToken.None);

        Assert.Equal(2, providers.Count);
        Assert.Contains("Google", providers);
        Assert.Contains("GitHub", providers);
    }

    [Fact]
    public async Task GetLinkedProviders_UserNotFound_ReturnsEmpty()
    {
        _userManager.FindByIdAsync(Arg.Any<string>()).Returns((ApplicationUser?)null);

        var providers = await _sut.GetLinkedProvidersAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Empty(providers);
    }

    #endregion

    // ────────── Helpers ──────────

    /// <summary>
    /// Creates a context on the shared store, standing for another request, that runs
    /// <paramref name="beforeClaim"/> between reading an <see cref="ExternalAuthState"/> and saving its claim.
    /// </summary>
    private MyProjectDbContext CreateContextWithStateClaimHook(Func<Task> beforeClaim) =>
        TestDbContextFactory.Create(_databaseName, _databaseRoot, new StateClaimInterceptor(beforeClaim));

    private void SetupStateCookie(string stateToken) =>
        _cookieService.GetCookie(CookieNames.ExternalAuthState).Returns(HashHelper.Sha256(stateToken));

    private void SetupLinkTarget(ApplicationUser user)
    {
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        _userManager.AddLoginAsync(user, Arg.Any<UserLoginInfo>()).Returns(IdentityResult.Success);
    }

    private async Task AssertRejectedBeforeExchangeAsync(Result<ExternalCallbackOutput> result)
    {
        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.ExternalAuth.InvalidState, result.Error);
        Assert.Equal(ErrorType.Validation, result.ErrorType);
        await _googleProvider.DidNotReceiveWithAnyArgs().ExchangeCodeAsync(default!, default!, default!, default);
        await _userManager.DidNotReceiveWithAnyArgs().AddLoginAsync(default!, default!);
    }

    private void SetupProviderExchange(
        string providerKey = "google-123",
        string email = "test@example.com",
        bool emailVerified = true)
    {
        _googleProvider.ExchangeCodeAsync(
                Arg.Any<ProviderCredentials>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ExternalUserInfo(providerKey, email, emailVerified, "Test", "User"));
    }

    private ExternalAuthService CreateMicrosoftSut(MockHttpMessageHandler handler)
    {
        _providerConfigService.GetCredentialsAsync("Microsoft", Arg.Any<CancellationToken>())
            .Returns(new ProviderCredentialsOutput("microsoft-client-id", "microsoft-client-secret"));

        var microsoftProvider = new MicrosoftAuthProvider(
            new MockHttpClientFactory(handler), Substitute.For<ILogger<MicrosoftAuthProvider>>());

        return CreateSut(microsoftProvider);
    }

    private ExternalAuthService CreateFacebookSut(MockHttpMessageHandler handler)
    {
        _providerConfigService.GetCredentialsAsync("Facebook", Arg.Any<CancellationToken>())
            .Returns(new ProviderCredentialsOutput("facebook-client-id", "facebook-client-secret"));

        var facebookProvider = new FacebookAuthProvider(
            new MockHttpClientFactory(handler), Substitute.For<ILogger<FacebookAuthProvider>>());

        return CreateSut(facebookProvider);
    }

    /// <summary>
    /// A Facebook token and profile response. Facebook gives no verification signal, so the provider
    /// always reports the email unverified.
    /// </summary>
    private static MockHttpMessageHandler FacebookExchange(string id, string email) => new MockHttpMessageHandler()
        .WithJsonResponse(new { access_token = "facebook-access-token" })
        .WithJsonResponse(new { id, email, first_name = "Test", last_name = "User" });

    private void SetupNewUserCreation()
    {
        _userManager.FindByEmailAsync(Arg.Any<string>()).Returns((ApplicationUser?)null);
        _userManager.CreateAsync(Arg.Any<ApplicationUser>()).Returns(IdentityResult.Success);
        _userManager.AddLoginAsync(Arg.Any<ApplicationUser>(), Arg.Any<UserLoginInfo>())
            .Returns(IdentityResult.Success);
    }

    private void SeedUserLogin(ApplicationUser user, string provider, string providerKey)
    {
        _dbContext.Set<IdentityUserLogin<Guid>>().Add(new IdentityUserLogin<Guid>
        {
            LoginProvider = provider,
            ProviderKey = providerKey,
            ProviderDisplayName = provider,
            UserId = user.Id
        });
        _dbContext.SaveChanges();

        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
    }

    private sealed class StateClaimInterceptor(Func<Task> beforeClaim) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } context
                && context.ChangeTracker.Entries<ExternalAuthState>().Any(e => e.State == EntityState.Modified))
            {
                await beforeClaim();
            }

            return result;
        }
    }
}
