using System.Data.Common;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Caching.Constants;
using MyProject.Application.Cookies;
using MyProject.Application.Cookies.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Telemetry;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Covers refresh token concurrency: the atomic claim, the reuse grace window, and revocation
/// that tolerates concurrent refreshes. Most tests use a shared <see cref="InMemoryDatabaseRoot"/>.
/// Claim races and the bulk fallback run on PostgreSQL to exercise real concurrency predicates and set-based updates.
/// </summary>
public class TokenSessionServiceTests : IDisposable
{
    private const string PresentedToken = "presented-token";
    private static readonly TimeSpan DefaultGrace = TimeSpan.FromSeconds(30);

    private readonly InMemoryDatabaseRoot _databaseRoot = new();
    private readonly string _databaseName = Guid.NewGuid().ToString();
    private readonly FakeTimeProvider _timeProvider = new(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly ITokenProvider _tokenProvider = Substitute.For<ITokenProvider>();
    private readonly ICookieService _cookieService = Substitute.For<ICookieService>();
    private readonly HybridCache _hybridCache = Substitute.For<HybridCache>();
    private readonly ILogger<TokenSessionService> _logger = Substitute.For<ILogger<TokenSessionService>>();
    private readonly List<MyProjectDbContext> _contexts = [];
    private readonly Guid _userId = Guid.NewGuid();
    private readonly ApplicationUser _user;
    private readonly TestMeterFactory _meterFactory = new();
    private readonly MetricCollector<long> _reuseDetections;

    public TokenSessionServiceTests()
    {
        _user = new ApplicationUser
        {
            Id = _userId,
            UserName = "concurrent@test.com",
            SecurityStamp = OriginalStamp
        };
        _tokenProvider.GenerateAccessToken(Arg.Any<ApplicationUser>(), Arg.Any<Guid>(), Arg.Any<AccessTokenWindow>()).Returns("new-access");
        _tokenProvider.GenerateRefreshToken().Returns("new-refresh");
        _reuseDetections = new MetricCollector<long>(_meterFactory, "MyProject", "myproject.auth.refresh_token.reuse_detected");

        using var seed = CreateContext();
        seed.Users.Add(_user);
        seed.SaveChanges();
    }

    public void Dispose()
    {
        foreach (var context in _contexts)
        {
            context.Dispose();
        }

        _reuseDetections.Dispose();
        _meterFactory.Dispose();
    }

    /// <summary>Asserts that exactly one reuse detection was recorded, with the given reason tag value.</summary>
    private void AssertSingleReuseDetection(string reason)
    {
        var measurement = Assert.Single(_reuseDetections.GetMeasurementSnapshot());
        Assert.Equal(1, measurement.Value);
        Assert.Equal(reason, Assert.Single(measurement.Tags, tag => tag.Key == "reason").Value);
        Assert.Single(measurement.Tags);
    }

    private DateTime UtcNow => _timeProvider.GetUtcNow().UtcDateTime;

    private MyProjectDbContext CreateContext(params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseInMemoryDatabase(_databaseName, _databaseRoot)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(interceptors)
            .Options;

        var context = new MyProjectDbContext(options);
        _contexts.Add(context);
        return context;
    }

    private TokenSessionService CreateSut(MyProjectDbContext dbContext, TimeSpan? reuseGracePeriod = null)
    {
        var authOptions = Options.Create(new AuthenticationOptions
        {
            Jwt = new AuthenticationOptions.JwtOptions
            {
                Key = "ThisIsATestSigningKeyThatIsAtLeast64CharactersLongForTestFixtures!",
                Issuer = "test-issuer",
                Audience = "test-audience",
                RefreshToken = new AuthenticationOptions.JwtOptions.RefreshTokenOptions
                {
                    ReuseGracePeriod = reuseGracePeriod ?? DefaultGrace
                }
            }
        });

        return new TokenSessionService(
            _tokenProvider, _timeProvider, _cookieService, _hybridCache,
            authOptions, dbContext, _logger, new AuthenticationMetrics(_meterFactory));
    }

    /// <summary>
    /// Creates a real Identity <see cref="UserManager{TUser}"/> backed by the given context, for tests that
    /// depend on genuine lockout behavior.
    /// </summary>
    private static UserManager<ApplicationUser> CreateRealUserManager(MyProjectDbContext context)
    {
        var store = new UserStore<ApplicationUser, ApplicationRole, MyProjectDbContext, Guid>(context);
        var identityOptions = Options.Create(new IdentityOptions
        {
            Lockout = { MaxFailedAccessAttempts = 5, DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5) }
        });

        return new UserManager<ApplicationUser>(store, identityOptions, new PasswordHasher<ApplicationUser>(),
            [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(),
            Substitute.For<IServiceProvider>(), NullLogger<UserManager<ApplicationUser>>.Instance);
    }

    private const string OriginalStamp = "original-stamp";

    private bool ErrorLogged(string messageFragment) => _logger.ReceivedCalls()
        .Any(c => c.GetMethodInfo().Name == nameof(ILogger.Log)
            && c.GetArguments()[0] is LogLevel.Error
            && c.GetArguments()[2]?.ToString()?.Contains(messageFragment, StringComparison.Ordinal) == true);

    private string? StoredStamp()
    {
        using var read = CreateContext();
        return read.Users.AsNoTracking().Single(u => u.Id == _userId).SecurityStamp;
    }

    private Func<Task> ConcurrentlyUpdateUser(Action<ApplicationUser> mutate) => async () =>
    {
        await using var other = CreateContext();
        var user = await other.Users.SingleAsync(u => u.Id == _userId);
        mutate(user);
        await other.SaveChangesAsync();
    };

    /// <summary>
    /// Fails every save that carries a modified <see cref="RefreshToken"/> with a non-concurrency exception.
    /// </summary>
    private sealed class FailingSaveInterceptor : SaveChangesInterceptor
    {
        public const string Message = "simulated database failure";

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var hasModifiedToken = eventData.Context is { } context
                && context.ChangeTracker.Entries<RefreshToken>().Any(e => e.State == EntityState.Modified);

            return hasModifiedToken
                ? throw new InvalidOperationException(Message)
                : ValueTask.FromResult(result);
        }
    }

    private async Task<Guid> SeedTokenAsync(
        string plainToken,
        bool isUsed = false,
        DateTime? usedAt = null,
        bool isInvalidated = false,
        DateTime? expiredAt = null,
        bool isPersistent = true)
    {
        await using var seed = CreateContext();
        var id = Guid.NewGuid();
        seed.AddSessionWithToken(new RefreshToken
        {
            Id = id,
            SessionId = id,
            Token = HashHelper.Sha256(plainToken),
            UserId = _userId,
            CreatedAt = UtcNow.AddHours(-1),
            ExpiredAt = expiredAt ?? UtcNow.AddDays(5),
            IsUsed = isUsed,
            UsedAt = usedAt,
            IsInvalidated = isInvalidated,
            IsPersistent = isPersistent
        });
        await seed.SaveChangesAsync();
        return id;
    }

    private async Task<List<RefreshToken>> ReadTokensAsync()
    {
        await using var read = CreateContext();
        return await read.RefreshTokens.AsNoTracking().Where(t => t.UserId == _userId).ToListAsync();
    }

    /// <summary>
    /// Runs a concurrent write through a separate context when the intercepted context saves a modified
    /// <see cref="RefreshToken"/> (once by default, or on every such save), simulating another request
    /// committing between this context's read and its save.
    /// </summary>
    private sealed class ConcurrentWriteInterceptor(
        Func<Task> concurrentWrite, bool fireEverySave = false, Type? watchedEntity = null)
        : SaveChangesInterceptor
    {
        private readonly Type _watchedEntity = watchedEntity ?? typeof(RefreshToken);
        private bool _fired;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var hasModifiedToken = eventData.Context is { } context
                && context.ChangeTracker.Entries()
                    .Any(e => e.Entity.GetType() == _watchedEntity && e.State == EntityState.Modified);

            if (hasModifiedToken && (fireEverySave || !_fired))
            {
                _fired = true;
                await concurrentWrite();
            }

            return result;
        }
    }

    /// <summary>
    /// Counts <c>SaveChanges</c> calls made through the intercepted context that carry refresh token changes.
    /// </summary>
    private sealed class TokenSaveCountingInterceptor : SaveChangesInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } context
                && context.ChangeTracker.Entries<RefreshToken>().Any(e => e.State != EntityState.Unchanged))
            {
                Count++;
            }

            return ValueTask.FromResult(result);
        }
    }

    private Func<Task> ConcurrentlyUpdate(Guid tokenId, Action<RefreshToken> mutate) => async () =>
    {
        await using var other = CreateContext();
        var token = await other.RefreshTokens.SingleAsync(t => t.Id == tokenId);
        mutate(token);
        await other.SaveChangesAsync();
    };

    private Func<Task> ConcurrentlyDelete(Guid tokenId) => async () =>
    {
        await using var other = CreateContext();
        other.RefreshTokens.Remove(await other.RefreshTokens.SingleAsync(t => t.Id == tokenId));
        await other.SaveChangesAsync();
    };

    private Func<Task> ConcurrentlyRefresh(string plainToken) => async () =>
    {
        var concurrent = await CreateSut(CreateContext()).RefreshTokenAsync(plainToken, false, CancellationToken.None);
        Assert.True(concurrent.IsSuccess);
    };

    private void AssertNoRevocation()
    {
        Assert.Equal(OriginalStamp, StoredStamp());
        _cookieService.DidNotReceive().DeleteCookie(Arg.Any<string>());
    }

    private async Task AssertFullRevocationAsync()
    {
        var tokens = await ReadTokensAsync();
        Assert.All(tokens, t => Assert.True(t.IsInvalidated));
        Assert.NotEqual(OriginalStamp, StoredStamp());
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.SecurityStamp(_userId), Arg.Any<CancellationToken>());
    }

    #region Concurrency token premise

    [Fact]
    public async Task ConcurrencyToken_SecondClaimOfSameToken_ThrowsConcurrencyException()
    {
        var tokenId = await SeedTokenAsync(PresentedToken);

        var first = CreateContext();
        var second = CreateContext();
        var firstToken = await first.RefreshTokens.SingleAsync(t => t.Id == tokenId);
        var secondToken = await second.RefreshTokens.SingleAsync(t => t.Id == tokenId);

        firstToken.IsUsed = true;
        await first.SaveChangesAsync();

        secondToken.IsUsed = true;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
    }

    #endregion

    [Fact]
    public async Task GenerateTokens_SameInstant_AssignsDistinctSessions()
    {
        _tokenProvider.GenerateRefreshToken().Returns("first", "second");
        var sut = CreateSut(CreateContext());
        Assert.NotNull(await sut.GenerateTokensAsync(_user, useCookies: false, rememberMe: false, null));
        Assert.NotNull(await sut.GenerateTokensAsync(_user, useCookies: false, rememberMe: false, null));

        var tokens = await ReadTokensAsync();
        foreach (var token in tokens)
        {
            Assert.NotNull(token.SessionId);
            await _tokenProvider.Received(1).GenerateAccessToken(_user, token.SessionId.Value, Arg.Any<AccessTokenWindow>());
        }

        Assert.Equal(2, tokens.Select(token => token.SessionId).Distinct().Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refresh_EmptySessionId_DeniedWithoutSuccessor(bool used)
    {
        await SeedTokenAsync(PresentedToken, isUsed: used, usedAt: used ? UtcNow : null);
        await using var db = CreateContext();
        (await db.RefreshTokens.SingleAsync()).SessionId = Guid.Empty;
        await db.SaveChangesAsync();

        var result = await CreateSut(CreateContext()).RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenInvalidated, result.Error);
        var original = Assert.Single(await ReadTokensAsync());
        Assert.Equal(used, original.IsUsed);
        Assert.Equal(0, original.ReissueCount);
        await _tokenProvider.DidNotReceive().GenerateAccessToken(Arg.Any<ApplicationUser>(), Arg.Any<Guid>(), Arg.Any<AccessTokenWindow>());
    }

    #region Normal rotation

    [Fact]
    public async Task Refresh_UnusedToken_RecordsUsedAtFromTimeProvider()
    {
        var tokenId = await SeedTokenAsync(PresentedToken);

        var result = await CreateSut(CreateContext()).RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.True(result.IsSuccess);
        var original = (await ReadTokensAsync()).Single(t => t.Id == tokenId);
        Assert.True(original.IsUsed);
        Assert.Equal(UtcNow, original.UsedAt);
        Assert.All(await ReadTokensAsync(), token => Assert.Equal(tokenId, token.SessionId));
    }

    [Fact]
    public async Task Refresh_SameTokenFromSecondRequestShortlyAfter_SucceedsWithoutRevocation()
    {
        var sessionId = await SeedTokenAsync(PresentedToken);

        var first = await CreateSut(CreateContext()).RefreshTokenAsync(PresentedToken, true, CancellationToken.None);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(50));
        var second = await CreateSut(CreateContext()).RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);
        AssertNoRevocation();
        await _tokenProvider.Received(2).GenerateAccessToken(Arg.Is<ApplicationUser>(u => u.Id == _userId), sessionId, Arg.Any<AccessTokenWindow>());

        var tokens = await ReadTokensAsync();
        Assert.Equal(3, tokens.Count);
        Assert.Equal(2, tokens.Count(t => !t.IsUsed && !t.IsInvalidated));
    }

    #endregion

    #region Reuse grace window

    [Fact]
    public async Task Refresh_UsedTokenWithinGracePeriod_IssuesSiblingInSameLineage()
    {
        var originalExpiry = UtcNow.AddDays(3);
        var usedAt = UtcNow.AddSeconds(-10);
        var tokenId = await SeedTokenAsync(PresentedToken, isUsed: true, usedAt: usedAt,
            expiredAt: originalExpiry, isPersistent: true);
        var otherId = await SeedTokenAsync("other-device-token");

        var result = await CreateSut(CreateContext()).RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("new-access", result.Value.AccessToken);
        Assert.Equal("new-refresh", result.Value.RefreshToken);

        AssertNoRevocation();
        _cookieService.Received(1).SetSecureCookie(CookieNames.AccessToken, "new-access", Arg.Any<DateTimeOffset?>());
        _cookieService.Received(1).SetSecureCookie(CookieNames.RefreshToken, "new-refresh",
            new DateTimeOffset(originalExpiry, TimeSpan.Zero));

        var tokens = await ReadTokensAsync();
        var original = tokens.Single(t => t.Id == tokenId);
        Assert.False(original.IsInvalidated);
        Assert.Equal(usedAt, original.UsedAt);
        Assert.False(tokens.Single(t => t.Id == otherId).IsInvalidated);

        var sibling = tokens.Single(t => t.Token == HashHelper.Sha256("new-refresh"));
        Assert.Equal(original.SessionId, sibling.SessionId);
        Assert.Equal(originalExpiry, sibling.ExpiredAt);
        Assert.True(sibling.IsPersistent);
        Assert.False(sibling.IsUsed);
        Assert.False(sibling.IsInvalidated);
    }

    [Fact]
    public async Task Refresh_UsedTokenWithinGracePeriod_PreservesSessionPersistence()
    {
        var originalExpiry = UtcNow.AddHours(5);
        await SeedTokenAsync(PresentedToken, isUsed: true, usedAt: UtcNow.AddSeconds(-1),
            expiredAt: originalExpiry, isPersistent: false);

        var result = await CreateSut(CreateContext()).RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.True(result.IsSuccess);
        var sibling = (await ReadTokensAsync()).Single(t => t.Token == HashHelper.Sha256("new-refresh"));
        Assert.Equal(originalExpiry, sibling.ExpiredAt);
        Assert.False(sibling.IsPersistent);
        _cookieService.Received(1).SetSecureCookie(CookieNames.RefreshToken, "new-refresh", null);
    }

    [Fact]
    public async Task Refresh_UsedTokenExactlyAtGraceBoundary_IsTreatedAsWithinWindow()
    {
        await SeedTokenAsync(PresentedToken, isUsed: true, usedAt: UtcNow - DefaultGrace);

        var result = await CreateSut(CreateContext()).RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.True(result.IsSuccess);
        AssertNoRevocation();
    }

    [Fact]
    public async Task Refresh_UsedTokenOutsideGracePeriod_RevokesAllSessions()
    {
        await SeedTokenAsync(PresentedToken, isUsed: true, usedAt: UtcNow - DefaultGrace - TimeSpan.FromSeconds(1));
        await SeedTokenAsync("other-device-token");

        var result = await CreateSut(CreateContext()).RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.TokenReused, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
        await AssertFullRevocationAsync();
        _cookieService.Received(1).DeleteCookie(CookieNames.AccessToken);
        _cookieService.Received(1).DeleteCookie(CookieNames.RefreshToken);
        Assert.DoesNotContain(await ReadTokensAsync(), t => t.Token == HashHelper.Sha256("new-refresh"));
        AssertSingleReuseDetection("reuse");
    }

    [Fact]
    public async Task Refresh_UsedTokenWithoutUsedAt_IsTreatedAsOutsideWindow()
    {
        await SeedTokenAsync(PresentedToken, isUsed: true, usedAt: null);

        var result = await CreateSut(CreateContext()).RefreshTokenAsync(PresentedToken, false, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenReused, result.Error);
        await AssertFullRevocationAsync();
    }

    [Fact]
    public async Task Refresh_GracePeriodZero_RevokesImmediatelyOnReuse()
    {
        await SeedTokenAsync(PresentedToken, isUsed: true, usedAt: UtcNow);
        await SeedTokenAsync("other-device-token");

        var result = await CreateSut(CreateContext(), TimeSpan.Zero)
            .RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenReused, result.Error);
        await AssertFullRevocationAsync();
        _cookieService.Received(1).DeleteCookie(CookieNames.RefreshToken);
    }

    [Fact]
    public async Task Refresh_SiblingIssuanceDoesNotSlideGraceWindow()
    {
        var usedAt = UtcNow;
        await SeedTokenAsync(PresentedToken, isUsed: true, usedAt: usedAt);

        _timeProvider.Advance(TimeSpan.FromSeconds(20));
        var insideWindow = await CreateSut(CreateContext()).RefreshTokenAsync(PresentedToken, false, CancellationToken.None);
        Assert.True(insideWindow.IsSuccess);

        _timeProvider.Advance(TimeSpan.FromSeconds(20));
        var afterWindow = await CreateSut(CreateContext()).RefreshTokenAsync(PresentedToken, false, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenReused, afterWindow.Error);
        await AssertFullRevocationAsync();
        Assert.Equal(usedAt, (await ReadTokensAsync()).Single(t => t.Token == HashHelper.Sha256(PresentedToken)).UsedAt);
    }

    [Fact]
    public async Task Refresh_UsedTokenWithinGracePeriodButExpired_FailsWithoutRevocation()
    {
        await SeedTokenAsync(PresentedToken, isUsed: true, usedAt: UtcNow.AddSeconds(-5),
            expiredAt: UtcNow.AddSeconds(-1));

        var result = await CreateSut(CreateContext()).RefreshTokenAsync(PresentedToken, false, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenExpired, result.Error);
        Assert.Equal(OriginalStamp, StoredStamp());
        Assert.Single(await ReadTokensAsync());
    }

    [Fact]
    public async Task Refresh_InvalidatedTokenWithinGracePeriod_Fails()
    {
        await SeedTokenAsync(PresentedToken, isUsed: true, usedAt: UtcNow.AddSeconds(-1), isInvalidated: true);

        var result = await CreateSut(CreateContext()).RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenInvalidated, result.Error);
        _cookieService.Received(1).DeleteCookie(CookieNames.RefreshToken);
        Assert.Single(await ReadTokensAsync());
    }

    [Fact]
    public async Task Refresh_ExpiredUnusedToken_Fails()
    {
        await SeedTokenAsync(PresentedToken, expiredAt: UtcNow.AddSeconds(-1));

        var result = await CreateSut(CreateContext()).RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenExpired, result.Error);
        var token = Assert.Single(await ReadTokensAsync());
        Assert.True(token.IsInvalidated);
        Assert.False(token.IsUsed);
    }

    #endregion

    #region Atomic claim race

    [Fact]
    public async Task Refresh_LosesClaimRace_FollowsGracePathWithoutRevocation()
    {
        var originalExpiry = UtcNow.AddDays(2);
        var tokenId = await SeedTokenAsync(PresentedToken, expiredAt: originalExpiry);
        var winnerUsedAt = UtcNow.AddMilliseconds(-5);

        var interceptor = new ConcurrentWriteInterceptor(ConcurrentlyUpdate(tokenId, t =>
        {
            t.IsUsed = true;
            t.UsedAt = winnerUsedAt;
        }));

        var result = await CreateSut(CreateContext(interceptor))
            .RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("new-refresh", result.Value.RefreshToken);
        AssertNoRevocation();
        _cookieService.Received(1).SetSecureCookie(CookieNames.RefreshToken, "new-refresh", Arg.Any<DateTimeOffset?>());

        var tokens = await ReadTokensAsync();
        Assert.Equal(2, tokens.Count);
        // The winner's UsedAt survives: proves the loser's claim was rejected rather than overwriting it
        Assert.Equal(winnerUsedAt, tokens.Single(t => t.Id == tokenId).UsedAt);
        var sibling = tokens.Single(t => t.Id != tokenId);
        Assert.Equal(originalExpiry, sibling.ExpiredAt);
        Assert.False(sibling.IsUsed);
    }

    [Fact]
    public async Task Refresh_LosesClaimRaceWithGraceDisabled_RevokesAllSessions()
    {
        var tokenId = await SeedTokenAsync(PresentedToken);
        var interceptor = new ConcurrentWriteInterceptor(ConcurrentlyUpdate(tokenId, t =>
        {
            t.IsUsed = true;
            t.UsedAt = UtcNow;
        }));

        var result = await CreateSut(CreateContext(interceptor), TimeSpan.Zero)
            .RefreshTokenAsync(PresentedToken, false, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenReused, result.Error);
        await AssertFullRevocationAsync();
    }

    [Fact]
    public async Task Refresh_TokenRevokedDuringClaim_FailsWithoutIssuingToken()
    {
        var tokenId = await SeedTokenAsync(PresentedToken);
        var interceptor = new ConcurrentWriteInterceptor(ConcurrentlyUpdate(tokenId, t => t.IsInvalidated = true));

        var result = await CreateSut(CreateContext(interceptor))
            .RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenInvalidated, result.Error);
        var token = Assert.Single(await ReadTokensAsync());
        Assert.False(token.IsUsed);
        Assert.True(token.IsInvalidated);
    }

    [Fact]
    public async Task Refresh_TokenDeletedDuringClaim_ReturnsNotFoundWithoutIssuingToken()
    {
        var tokenId = await SeedTokenAsync(PresentedToken);
        var interceptor = new ConcurrentWriteInterceptor(ConcurrentlyDelete(tokenId));

        var result = await CreateSut(CreateContext(interceptor))
            .RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenNotFound, result.Error);
        Assert.Empty(await ReadTokensAsync());
        Assert.Equal(OriginalStamp, StoredStamp());
    }

    [Fact]
    public async Task Refresh_ExpiredTokenChangedConcurrently_StillReturnsExpired()
    {
        var tokenId = await SeedTokenAsync(PresentedToken, expiredAt: UtcNow.AddSeconds(-1));
        var interceptor = new ConcurrentWriteInterceptor(ConcurrentlyUpdate(tokenId, t => t.IsInvalidated = true));

        var result = await CreateSut(CreateContext(interceptor))
            .RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenExpired, result.Error);
        var token = Assert.Single(await ReadTokensAsync());
        Assert.True(token.IsInvalidated);
    }

    [Fact]
    public async Task Refresh_UserLockedOutByFailedLogins_StillRefreshes()
    {
        // Failed-login lockout must not be usable to log a victim out: anyone who knows the email can
        // trigger it. Only an admin lock (which revokes all sessions itself) ends existing sessions.
        await SeedTokenAsync(PresentedToken);
        await SeedTokenAsync("other-device-token");
        var context = CreateContext();
        using var realUserManager = CreateRealUserManager(context);

        var user = await realUserManager.FindByIdAsync(_userId.ToString());
        Assert.NotNull(user);
        await realUserManager.SetLockoutEnabledAsync(user, true);
        while (!await realUserManager.IsLockedOutAsync(user))
        {
            await realUserManager.AccessFailedAsync(user);
        }

        var result = await CreateSut(context)
            .RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.True(result.IsSuccess);
        _cookieService.DidNotReceive().DeleteCookie(Arg.Any<string>());
        var tokens = await ReadTokensAsync();
        Assert.Equal(3, tokens.Count);
        Assert.All(tokens, t => Assert.False(t.IsInvalidated));
    }

    #endregion

    #region Sibling issuance race and cap

    [Fact]
    public async Task Refresh_SiblingIssuance_IncrementsParentReissueCount()
    {
        var tokenId = await SeedTokenAsync(PresentedToken, isUsed: true, usedAt: UtcNow.AddSeconds(-1));

        var result = await CreateSut(CreateContext()).RefreshTokenAsync(PresentedToken, false, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, (await ReadTokensAsync()).Single(t => t.Id == tokenId).ReissueCount);
    }

    [Fact]
    public async Task Refresh_ReissueCapReached_RevokesAllSessions()
    {
        await SeedTokenAsync(PresentedToken, isUsed: true, usedAt: UtcNow.AddSeconds(-1));
        await using (var seed = CreateContext())
        {
            var parent = await seed.RefreshTokens.SingleAsync();
            parent.ReissueCount = TokenSessionService.MaxReissuesPerToken;
            await seed.SaveChangesAsync();
        }
        await SeedTokenAsync("other-device-token");

        var result = await CreateSut(CreateContext()).RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenReused, result.Error);
        await AssertFullRevocationAsync();
        _cookieService.Received(1).DeleteCookie(CookieNames.RefreshToken);
        AssertSingleReuseDetection("reissue_cap");
    }

    [Fact]
    public async Task Refresh_PresentationBeyondCapWithinWindow_RevokesAllSessions()
    {
        await SeedTokenAsync(PresentedToken, isUsed: true, usedAt: UtcNow.AddSeconds(-1));
        var counter = 0;
        _tokenProvider.GenerateRefreshToken().Returns(_ => $"sibling-{++counter}");

        for (var i = 0; i < TokenSessionService.MaxReissuesPerToken; i++)
        {
            var sibling = await CreateSut(CreateContext()).RefreshTokenAsync(PresentedToken, false, CancellationToken.None);
            Assert.True(sibling.IsSuccess);
        }

        var beyondCap = await CreateSut(CreateContext()).RefreshTokenAsync(PresentedToken, false, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenReused, beyondCap.Error);
        await AssertFullRevocationAsync();
        Assert.Equal(TokenSessionService.MaxReissuesPerToken + 1, (await ReadTokensAsync()).Count);
        // The siblings issued within the window are benign concurrent refreshes, not reuse
        AssertSingleReuseDetection("reissue_cap");
    }

    [Fact]
    public async Task Refresh_RevocationCommitsBeforeSiblingIssuance_FailsClosed()
    {
        var tokenId = await SeedTokenAsync(PresentedToken, isUsed: true, usedAt: UtcNow.AddSeconds(-1));
        var interceptor = new ConcurrentWriteInterceptor(ConcurrentlyUpdate(tokenId, t => t.IsInvalidated = true));

        var result = await CreateSut(CreateContext(interceptor))
            .RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenInvalidated, result.Error);
        var token = Assert.Single(await ReadTokensAsync());
        Assert.True(token.IsInvalidated);
        Assert.Equal(0, token.ReissueCount);
    }

    [Fact]
    public async Task Refresh_ConcurrentSiblingIssuedFirst_RedecidesOnFreshReissueCount()
    {
        var tokenId = await SeedTokenAsync(PresentedToken, isUsed: true, usedAt: UtcNow.AddSeconds(-1));
        var interceptor = new ConcurrentWriteInterceptor(ConcurrentlyUpdate(tokenId, t => t.ReissueCount++));

        var result = await CreateSut(CreateContext(interceptor))
            .RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.True(result.IsSuccess);
        AssertNoRevocation();
        var tokens = await ReadTokensAsync();
        Assert.Equal(2, tokens.Count);
        Assert.Equal(2, tokens.Single(t => t.Id == tokenId).ReissueCount);
    }

    [Fact]
    public async Task Refresh_ConcurrentSiblingReachesCap_RevokesAllSessions()
    {
        var tokenId = await SeedTokenAsync(PresentedToken, isUsed: true, usedAt: UtcNow.AddSeconds(-1));
        var interceptor = new ConcurrentWriteInterceptor(ConcurrentlyUpdate(tokenId,
            t => t.ReissueCount = TokenSessionService.MaxReissuesPerToken));

        var result = await CreateSut(CreateContext(interceptor))
            .RefreshTokenAsync(PresentedToken, false, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenReused, result.Error);
        await AssertFullRevocationAsync();
    }

    #endregion

    #region Revocation

    [Fact]
    public async Task RevokeUserTokens_TokenClaimedConcurrently_StillInvalidatesEverything()
    {
        var claimedId = await SeedTokenAsync("token-a");
        await SeedTokenAsync("token-b");
        var interceptor = new ConcurrentWriteInterceptor(ConcurrentlyUpdate(claimedId, t =>
        {
            t.IsUsed = true;
            t.UsedAt = UtcNow;
        }));

        await CreateSut(CreateContext(interceptor)).RevokeUserTokensAsync(_userId);

        var tokens = await ReadTokensAsync();
        Assert.Equal(2, tokens.Count);
        Assert.All(tokens, t => Assert.True(t.IsInvalidated));
        Assert.NotEqual(OriginalStamp, StoredStamp());
    }

    [Fact]
    public async Task RevokeUserTokens_RotationCommitsBeforeRevokeSaves_SuccessorAlsoInvalidated()
    {
        await SeedTokenAsync(PresentedToken);
        await SeedTokenAsync("other-device-token");
        var interceptor = new ConcurrentWriteInterceptor(ConcurrentlyRefresh(PresentedToken));

        await CreateSut(CreateContext(interceptor)).RevokeUserTokensAsync(_userId);

        var tokens = await ReadTokensAsync();
        Assert.Equal(3, tokens.Count);
        Assert.Contains(tokens, t => t.Token == HashHelper.Sha256("new-refresh"));
        Assert.All(tokens, t => Assert.True(t.IsInvalidated));
    }

    [Fact]
    public async Task RevokeUserTokens_SiblingCommitsBeforeRevokeSaves_SiblingAlsoInvalidated()
    {
        await SeedTokenAsync(PresentedToken, isUsed: true, usedAt: UtcNow.AddSeconds(-1));
        var interceptor = new ConcurrentWriteInterceptor(ConcurrentlyRefresh(PresentedToken));

        await CreateSut(CreateContext(interceptor)).RevokeUserTokensAsync(_userId);

        var tokens = await ReadTokensAsync();
        Assert.Equal(2, tokens.Count);
        Assert.Contains(tokens, t => t.Token == HashHelper.Sha256("new-refresh"));
        Assert.All(tokens, t => Assert.True(t.IsInvalidated));
    }

    [Fact]
    public async Task RevokeUserTokens_NoActiveTokens_SavesNoTokenChangesAndStillRotatesStamp()
    {
        await SeedTokenAsync(PresentedToken, isInvalidated: true);
        var tokenSaves = new TokenSaveCountingInterceptor();

        await CreateSut(CreateContext(tokenSaves)).RevokeUserTokensAsync(_userId);

        Assert.Equal(0, tokenSaves.Count);
        Assert.NotEqual(OriginalStamp, StoredStamp());
    }

    [Fact]
    public async Task RevokeUserTokens_InMemory_MarksSessionRecordsOnceAndOnlyForTheAccount()
    {
        var sessionId = await SeedTokenAsync(PresentedToken);
        var otherUserId = Guid.NewGuid();
        await using (var seed = CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = otherUserId, UserName = "other@test.com" });
            seed.Add(new UserSession { Id = Guid.NewGuid(), UserId = otherUserId, CreatedAt = UtcNow, ExpiresAt = UtcNow.AddDays(1), IsPersistent = false });
            await seed.SaveChangesAsync();
        }

        await CreateSut(CreateContext()).RevokeUserTokensAsync(_userId);
        _timeProvider.Advance(TimeSpan.FromMinutes(1));
        await CreateSut(CreateContext()).RevokeUserTokensAsync(_userId);

        await using var read = CreateContext();
        Assert.Equal(UtcNow.AddMinutes(-1), (await read.Set<UserSession>().SingleAsync(s => s.Id == sessionId)).RevokedAt);
        Assert.Null((await read.Set<UserSession>().SingleAsync(s => s.UserId == otherUserId)).RevokedAt);
        Assert.True((await read.RefreshTokens.SingleAsync()).IsInvalidated);
    }

    [Fact]
    public async Task RevokeUserTokens_InMemory_LegacyFamiliesWithoutRecords_WriteNoSessions()
    {
        await SeedTokenAsync(PresentedToken);

        await using (var seed = CreateContext())
        {
            seed.Remove(await seed.Set<UserSession>().SingleAsync());
            await seed.SaveChangesAsync();
        }

        await CreateSut(CreateContext()).RevokeUserTokensAsync(_userId);

        await using var read = CreateContext();
        Assert.Empty(await read.Set<UserSession>().ToListAsync());
        Assert.True((await read.RefreshTokens.SingleAsync()).IsInvalidated);
    }

    [Fact]
    public async Task RevokeUserTokens_RotatesStampInIdentityFormat()
    {
        await CreateSut(CreateContext()).RevokeUserTokensAsync(_userId);

        // Same format as Identity's NewSecurityStamp: Base32 (RFC 4648, no padding) of 20 random bytes
        Assert.Matches("^[A-Z2-7]{32}$", StoredStamp());
    }

    [Theory]
    [InlineData("rotated-stamp", false)]
    [InlineData(OriginalStamp, true)]
    public async Task GenerateTokens_AccountChangedSinceItWasRead_IssuesNothing(string storedStamp, bool locked)
    {
        await ConcurrentlyUpdateUser(user =>
        {
            user.SecurityStamp = storedStamp;
            user.LockoutEnabled = true;
            user.LockoutEnd = locked ? _timeProvider.GetUtcNow().AddMinutes(5) : null;
        })();

        var tokens = await CreateSut(CreateContext()).GenerateTokensAsync(_user, useCookies: true, rememberMe: false, null);

        Assert.Null(tokens);
        _cookieService.DidNotReceiveWithAnyArgs().SetSecureCookie(default!, default!, default);
        await using var read = CreateContext();
        Assert.Empty(await read.RefreshTokens.ToListAsync());
    }

    [Fact]
    public async Task RevokeUserTokens_TokenSavedBeforeTheRotation_IsInvalidatedAndTheStampRotatesAgain()
    {
        // Its token could already have been refreshed into an access token with the first new stamp
        var interceptor = new ConcurrentWriteInterceptor(
            () => SeedTokenAsync(PresentedToken), watchedEntity: typeof(ApplicationUser));

        await CreateSut(CreateContext(interceptor)).RevokeUserTokensAsync(_userId);

        await using var read = CreateContext();
        Assert.True((await read.RefreshTokens.SingleAsync()).IsInvalidated);
        await _hybridCache.Received(2).RemoveAsync(CacheKeys.SecurityStamp(_userId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RevokeUserTokens_RotationFails_StillInvalidatesATokenSavedBeforeItAndRotates()
    {
        var failure = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<ApplicationUser>().Any(e => e.State == EntityState.Modified),
            async () =>
            {
                await SeedTokenAsync(PresentedToken);
                throw new InvalidOperationException("simulated rotation failure");
            });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateSut(CreateContext(failure)).RevokeUserTokensAsync(_userId));

        await using var read = CreateContext();
        Assert.True((await read.RefreshTokens.SingleAsync()).IsInvalidated);
        Assert.NotEqual(OriginalStamp, StoredStamp());
    }

    private async Task<RefreshToken> SeedSessionAsync(IdentityPostgresDatabase database)
    {
        await using var seed = database.CreateContext();
        var id = Guid.NewGuid();
        var parent = new RefreshToken
        {
            Id = id,
            SessionId = id,
            Token = HashHelper.Sha256(PresentedToken),
            UserId = _userId,
            CreatedAt = UtcNow.AddHours(-1),
            ExpiredAt = UtcNow.AddDays(1),
            IsPersistent = true
        };
        seed.Users.Add(_user);
        seed.AddSessionWithToken(parent);
        await seed.SaveChangesAsync();
        return parent;
    }

    [PostgresFact]
    public async Task Refresh_CompetingRefreshCommits_OnlyWinnerAndGraceSiblingSurvive()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var original = await SeedSessionAsync(database);
        var claimedAt = UtcNow;
        _tokenProvider.GenerateRefreshToken().Returns("stale", "winner", "sibling");
        var saves = new TokenSaveCountingInterceptor();
        var interceptor = new ConcurrentWriteInterceptor(async () =>
        {
            await using var other = database.CreateContext();
            var winner = await CreateSut(other).RefreshTokenAsync(PresentedToken, false, CancellationToken.None);
            Assert.True(winner.IsSuccess);
            Assert.Equal("winner", winner.Value.RefreshToken);
            _timeProvider.Advance(TimeSpan.FromSeconds(1));
        });
        await using var context = database.CreateContext(interceptor, saves);
        var result = await CreateSut(context).RefreshTokenAsync(PresentedToken, false, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("sibling", result.Value.RefreshToken);
        // Failed claim and sibling only. A compensating delete would require another save.
        Assert.Equal(2, saves.Count);
        await using var read = database.CreateContext();
        var tokens = await read.RefreshTokens.ToListAsync();
        Assert.DoesNotContain(tokens, t => t.Token == HashHelper.Sha256("stale"));
        var parent = Assert.Single(tokens, t => t.Id == original.Id);
        Assert.True(parent.IsUsed);
        Assert.Equal(claimedAt, parent.UsedAt);
        Assert.Equal(1, parent.ReissueCount);
        var successors = tokens.Where(t => t.Id != original.Id).ToList();
        Assert.Equal(2, successors.Count);
        Assert.Contains(successors, t => t.Token == HashHelper.Sha256("winner"));
        Assert.Contains(successors, t => t.Token == HashHelper.Sha256("sibling"));
        Assert.All(successors, token =>
        {
            Assert.Equal(original.SessionId, token.SessionId);
            Assert.Equal(_userId, token.UserId);
            Assert.Equal(original.ExpiredAt, token.ExpiredAt);
            Assert.True(token.IsPersistent);
            Assert.False(token.IsUsed || token.IsInvalidated);
        });
    }

    [PostgresFact]
    public async Task Refresh_CompetingRevocationCommits_StaleClaimLeavesNoSuccessor()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await SeedSessionAsync(database);
        var saves = new TokenSaveCountingInterceptor();
        var interceptor = new ConcurrentWriteInterceptor(async () =>
        {
            await using var other = database.CreateContext();
            await CreateSut(other).RevokeUserTokensAsync(_userId);
        });
        await using var context = database.CreateContext(interceptor, saves);
        var result = await CreateSut(context).RefreshTokenAsync(PresentedToken, false, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenInvalidated, result.Error);
        Assert.Equal(1, saves.Count);
        await using var read = database.CreateContext();
        var parent = Assert.Single(await read.RefreshTokens.ToListAsync());
        Assert.True(parent.IsInvalidated);
        Assert.False(parent.IsUsed);
        Assert.NotEqual(OriginalStamp, (await read.Users.SingleAsync(u => u.Id == _userId)).SecurityStamp);
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.SecurityStamp(_userId), CancellationToken.None);
    }

    [PostgresFact]
    public async Task RevokeUserTokens_CompetingRefreshCommits_RetryInvalidatesSuccessor()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await SeedSessionAsync(database);
        var interceptor = new ConcurrentWriteInterceptor(async () =>
        {
            await using var other = database.CreateContext();
            var result = await CreateSut(other).RefreshTokenAsync(PresentedToken, false, CancellationToken.None);
            Assert.True(result.IsSuccess);
        });
        await using var context = database.CreateContext(interceptor);
        await CreateSut(context).RevokeUserTokensAsync(_userId);

        await using var read = database.CreateContext();
        var tokens = await read.RefreshTokens.ToListAsync();
        Assert.Equal(2, tokens.Count);
        Assert.Contains(tokens, t => t.Token == HashHelper.Sha256("new-refresh"));
        Assert.All(tokens, token => Assert.True(token.IsInvalidated));
        Assert.NotEqual(OriginalStamp, (await read.Users.SingleAsync(u => u.Id == _userId)).SecurityStamp);
    }

    [PostgresFact]
    public async Task RevokeUserTokens_WhenBulkPassesCannotCatchUp_ReportsFailureAndStillRotatesStamp()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var original = await SeedSessionAsync(database);
        var conflicts = new ConcurrentWriteInterceptor(async () =>
        {
            await using var other = database.CreateContext();
            await other.RefreshTokens.Where(t => t.Id == original.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.ReissueCount, t => t.ReissueCount + 1));
        }, fireEverySave: true);
        var signIns = new AfterTokenBulkUpdate(async () =>
        {
            await using var other = database.CreateContext();
            other.RefreshTokens.Add(new RefreshToken
            {
                Id = Guid.NewGuid(),
                UserId = _userId,
                Token = Guid.NewGuid().ToString(),
                CreatedAt = UtcNow,
                ExpiredAt = UtcNow.AddDays(1)
            });
            await other.SaveChangesAsync();
        });
        await using var context = database.CreateContext(conflicts, signIns);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateSut(context).RevokeUserTokensAsync(_userId));

        Assert.Contains("did not converge", error.Message);
        await using var verify = database.CreateContext();
        Assert.NotEqual(OriginalStamp, (await verify.Users.SingleAsync()).SecurityStamp);
        Assert.Empty(await verify.RefreshTokens.Where(t => !t.IsInvalidated).ToListAsync());
    }

    private sealed class AfterTokenBulkUpdate(Func<Task> signIn) : DbCommandInterceptor
    {
        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("UPDATE auth.\"RefreshTokens\"", StringComparison.Ordinal))
            {
                await signIn();
            }

            return result;
        }
    }

    [PostgresFact]
    public async Task RevokeUserTokens_PersistentConflicts_BulkFallbackInvalidatesOnlyTargetSessions()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var bystander = new ApplicationUser { Id = Guid.NewGuid(), UserName = "bystander", SecurityStamp = OriginalStamp };
        var contested = Token(_userId);
        await using (var seed = database.CreateContext())
        {
            seed.Users.AddRange(_user, bystander);
            seed.RefreshTokens.AddRange(contested, Token(_userId), Token(bystander.Id));
            seed.TwoFactorChallenges.AddRange(Challenge(_userId), Challenge(bystander.Id));
            seed.AddRange(Session(_userId), Session(bystander.Id));
            await seed.SaveChangesAsync();
        }

        // Every tracked revocation reads a stale ReissueCount. PostgreSQL rejects the whole
        // batch, including any earlier token updates, until the unguarded bulk pass runs.
        var interceptor = new ConcurrentWriteInterceptor(async () =>
        {
            await using var other = database.CreateContext();
            var token = await other.RefreshTokens.SingleAsync(t => t.Id == contested.Id);
            token.ReissueCount++;
            await other.SaveChangesAsync();
        }, fireEverySave: true);
        await using var context = database.CreateContext(interceptor);
        await CreateSut(context).RevokeUserTokensAsync(_userId);

        Assert.True(ErrorLogged("falling back to a bulk update"));
        Assert.False(ErrorLogged("Refresh token invalidation failed"));
        await using var read = database.CreateContext();
        var tokens = await read.RefreshTokens.ToListAsync();
        var revoked = tokens.Where(t => t.UserId == _userId).ToList();
        Assert.Equal(2, revoked.Count);
        Assert.All(revoked, t => Assert.True(t.IsInvalidated));
        Assert.Equal(3, Assert.Single(revoked, t => t.Id == contested.Id).ReissueCount);
        Assert.False(Assert.Single(tokens, t => t.UserId == bystander.Id).IsInvalidated);
        var challenges = await read.TwoFactorChallenges.ToListAsync();
        Assert.True(Assert.Single(challenges, c => c.UserId == _userId).IsUsed);
        Assert.False(Assert.Single(challenges, c => c.UserId == bystander.Id).IsUsed);
        var sessions = await read.Set<UserSession>().ToListAsync();
        Assert.Equal(UtcNow, Assert.Single(sessions, s => s.UserId == _userId).RevokedAt);
        Assert.Null(Assert.Single(sessions, s => s.UserId == bystander.Id).RevokedAt);
        var users = await read.Users.ToListAsync();
        Assert.Matches("^[A-Z2-7]{32}$", Assert.Single(users, u => u.Id == _userId).SecurityStamp!);
        Assert.Equal(OriginalStamp, Assert.Single(users, u => u.Id == bystander.Id).SecurityStamp);
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.SecurityStamp(_userId), CancellationToken.None);

        RefreshToken Token(Guid owner) => new()
        {
            Id = Guid.NewGuid(),
            UserId = owner,
            Token = HashHelper.Sha256(Guid.NewGuid().ToString()),
            CreatedAt = UtcNow,
            ExpiredAt = UtcNow.AddDays(1)
        };

        UserSession Session(Guid owner) => new()
        {
            Id = Guid.NewGuid(),
            UserId = owner,
            CreatedAt = UtcNow,
            ExpiresAt = UtcNow.AddDays(1),
            IsPersistent = false
        };

        TwoFactorChallenge Challenge(Guid owner) => new()
        {
            Id = Guid.NewGuid(),
            UserId = owner,
            Token = Guid.NewGuid().ToString("N"),
            CreatedAt = UtcNow,
            ExpiresAt = UtcNow.AddMinutes(5)
        };
    }

    [Fact]
    public async Task RevokeUserTokens_NonConcurrencyFailure_DetachesPendingEditsThenStillRotatesStamp()
    {
        await SeedTokenAsync(PresentedToken);
        await SeedTokenAsync("other-device-token");
        await using (var seed = CreateContext())
        {
            seed.TwoFactorChallenges.Add(new TwoFactorChallenge { Id = Guid.NewGuid(), Token = "open", UserId = _userId });
            await seed.SaveChangesAsync();
        }

        // The interceptor fails every save that still carries a modified refresh token, so the stamp
        // rotation's own save can only succeed if the pending token edits were detached first.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateSut(CreateContext(new FailingSaveInterceptor())).RevokeUserTokensAsync(_userId));

        Assert.Equal(FailingSaveInterceptor.Message, ex.Message);
        Assert.True(ErrorLogged("Refresh token invalidation failed"));
        await using var read = CreateContext();
        Assert.True((await read.TwoFactorChallenges.SingleAsync()).IsUsed);
        Assert.NotEqual(OriginalStamp, StoredStamp());
        // The invalidation is tried again after the rotation, and the stamp rotates again because it failed
        await _hybridCache.Received(2).RemoveAsync(CacheKeys.SecurityStamp(_userId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RevokeUserTokens_StampConcurrencyConflict_RetriesWithReloadedUser()
    {
        await SeedTokenAsync(PresentedToken);
        var interceptor = new ConcurrentWriteInterceptor(
            ConcurrentlyUpdateUser(u => u.ConcurrencyStamp = Guid.NewGuid().ToString()),
            watchedEntity: typeof(ApplicationUser));

        await CreateSut(CreateContext(interceptor)).RevokeUserTokensAsync(_userId);

        Assert.NotEqual(OriginalStamp, StoredStamp());
        Assert.All(await ReadTokensAsync(), t => Assert.True(t.IsInvalidated));
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.SecurityStamp(_userId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RevokeUserTokens_StampConflictOnCallerTrackedUser_ReloadsTrackedEntryAndRetries()
    {
        // Production path: the caller (e.g. AdminService) already loaded the user on the shared context,
        // so the rotation works on that tracked instance and must reload it after a conflict.
        await SeedTokenAsync(PresentedToken);
        var interceptor = new ConcurrentWriteInterceptor(
            ConcurrentlyUpdateUser(u =>
            {
                u.Email = "changed-concurrently@test.com";
                u.ConcurrencyStamp = Guid.NewGuid().ToString();
            }),
            watchedEntity: typeof(ApplicationUser));
        var context = CreateContext(interceptor);
        var tracked = await context.Users.SingleAsync(u => u.Id == _userId);

        await CreateSut(context).RevokeUserTokensAsync(_userId);

        Assert.NotEqual(OriginalStamp, StoredStamp());
        Assert.Equal(StoredStamp(), tracked.SecurityStamp);
        Assert.Equal("changed-concurrently@test.com", tracked.Email);
    }

    [Fact]
    public async Task RevokeUserTokens_StampRotationKeepsConflicting_LogsErrorThrowsAndStillEvictsCache()
    {
        await SeedTokenAsync(PresentedToken);
        var interceptor = new ConcurrentWriteInterceptor(
            ConcurrentlyUpdateUser(u => u.ConcurrencyStamp = Guid.NewGuid().ToString()),
            fireEverySave: true, watchedEntity: typeof(ApplicationUser));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateSut(CreateContext(interceptor)).RevokeUserTokensAsync(_userId));

        Assert.Contains("Security stamp rotation failed", ex.Message, StringComparison.Ordinal);
        Assert.True(ErrorLogged("Security stamp rotation failed"));
        Assert.Equal(OriginalStamp, StoredStamp());
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.SecurityStamp(_userId), Arg.Any<CancellationToken>());
        Assert.All(await ReadTokensAsync(), t => Assert.True(t.IsInvalidated));
    }

    [Fact]
    public async Task Refresh_ReuseRevocationThrows_StillDeletesCookies()
    {
        await SeedTokenAsync(PresentedToken, isUsed: true, usedAt: null);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateSut(CreateContext(new FailingSaveInterceptor()))
                .RefreshTokenAsync(PresentedToken, true, CancellationToken.None));

        _cookieService.Received(1).DeleteCookie(CookieNames.AccessToken);
        _cookieService.Received(1).DeleteCookie(CookieNames.RefreshToken);
        Assert.NotEqual(OriginalStamp, StoredStamp());
    }

    #endregion
}
