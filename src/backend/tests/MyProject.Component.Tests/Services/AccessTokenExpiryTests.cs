using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Net.Http.Headers;
using MyProject.Application.Cookies.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cookies;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Telemetry;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Pins that an access token and its persistent cookie never outlive the refresh family that issued them, with
/// real signed JWTs, real <c>Set-Cookie</c> headers and sub-second clock positions.
/// </summary>
public sealed class AccessTokenExpiryTests : IDisposable
{
    private const string SigningKey = "ThisIsATestSigningKeyThatIsAtLeast64CharactersLongForTestFixtures!";
    private const string PresentedToken = "presented-token";
    private const string OriginalStamp = "original-stamp";
    private static readonly TimeSpan AccessLifetime = TimeSpan.FromHours(2);
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan PersistentLifetime = TimeSpan.FromDays(1);

    /// <summary>A whole second; tests move the clock to sub-second offsets from it.</summary>
    private static readonly DateTimeOffset T = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly InMemoryDatabaseRoot _databaseRoot = new();
    private readonly string _databaseName = Guid.NewGuid().ToString();
    private readonly List<MyProjectDbContext> _contexts = [];
    private readonly FakeTimeProvider _timeProvider = new(T);
    private readonly DefaultHttpContext _httpContext = new();
    private readonly TestMeterFactory _meterFactory = new();
    private readonly MetricCollector<long> _reuseDetections;
    private readonly ApplicationUser _user = new()
    {
        Id = Guid.NewGuid(),
        UserName = "expiry@test.com",
        SecurityStamp = OriginalStamp
    };

    public AccessTokenExpiryTests()
    {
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

    #region AccessTokenWindow.TryCreate

    [Theory]
    [InlineData(0, 7_200_000, 86_400_000, 7_200)]          // early refresh: the full configured lifetime
    [InlineData(300, 7_200_000, 86_400_000, 7_200)]        // fractional now rounds exp down, never up
    [InlineData(300, 7_200_000, 1_800_700, 1_800)]         // capped at a fractional deadline, rounded down
    [InlineData(300, 600_000, 600_300, 600)]               // lifetime and deadline coincide
    [InlineData(300, 7_200_000, 1_200, 1)]                 // under a second left, but a later second exists
    [InlineData(999, 7_200_000, 1_000, 1)]                 // one millisecond left, still after the nbf second
    [InlineData(0, 7_200_000, 1_000, 1)]
    public void TryCreate_UsableFamily_ReturnsEarlierOfLifetimeAndDeadlineOnWholeSecond(
        int nowMs, int lifetimeMs, int deadlineMs, int expectedExpirySeconds)
    {
        var now = T.AddMilliseconds(nowMs);

        var window = AccessTokenWindow.TryCreate(now, TimeSpan.FromMilliseconds(lifetimeMs), At(deadlineMs));

        Assert.NotNull(window);
        Assert.Equal(now, window.Value.IssuedAt);
        Assert.Equal(T.AddSeconds(expectedExpirySeconds), window.Value.ExpiresAt);
    }

    [Theory]
    [InlineData(0, 0)]          // exactly at the deadline
    [InlineData(500, 500)]      // exactly at a fractional deadline
    [InlineData(300, 900)]      // before the deadline, but exp would round to the nbf second
    [InlineData(700, 200)]      // past the deadline within the same second
    [InlineData(0, -1)]         // past the deadline
    public void TryCreate_AtOrEffectivelyPastDeadline_ReturnsNull(int nowMs, int deadlineMs)
    {
        Assert.Null(AccessTokenWindow.TryCreate(T.AddMilliseconds(nowMs), AccessLifetime, At(deadlineMs)));
    }

    #endregion

    #region Sign-in

    [Fact]
    public async Task SignIn_NonPersistentShorterThanAccessLifetime_CapsJwtAndKeepsSessionCookies()
    {
        _timeProvider.SetUtcNow(T.AddMilliseconds(400));

        var output = await CreateSut().GenerateTokensAsync(_user, useCookies: true, rememberMe: false);

        Assert.NotNull(output);
        var jwt = Read(output.AccessToken);
        Assert.Equal(T.Add(SessionLifetime).UtcDateTime, jwt.ValidTo);
        Assert.Equal(T.UtcDateTime, jwt.ValidFrom);
        Assert.Null(Cookie(CookieNames.AccessToken).Expires);
        Assert.Null(Cookie(CookieNames.RefreshToken).Expires);
        var stored = Assert.Single(await ReadTokensAsync());
        Assert.Equal(T.AddMilliseconds(400).Add(SessionLifetime).UtcDateTime, stored.ExpiredAt);
    }

    [Fact]
    public async Task SignIn_Persistent_AccessCookieExpiresWithJwt()
    {
        _timeProvider.SetUtcNow(T.AddMilliseconds(600));

        var output = await CreateSut().GenerateTokensAsync(_user, useCookies: true, rememberMe: true);

        Assert.NotNull(output);
        var jwt = Read(output.AccessToken);
        Assert.Equal(T.Add(AccessLifetime).UtcDateTime, jwt.ValidTo);
        Assert.Equal(T.Add(AccessLifetime), Cookie(CookieNames.AccessToken).Expires);
        Assert.Equal(T.Add(PersistentLifetime), Cookie(CookieNames.RefreshToken).Expires);
    }

    #endregion

    #region Rotation and grace siblings

    [Fact]
    public async Task Refresh_FarFromDeadline_KeepsFullAccessLifetime()
    {
        _timeProvider.SetUtcNow(T.AddMilliseconds(300));
        var deadline = At(20 * 3_600_000);
        await SeedTokenAsync(deadline);

        var result = await CreateSut().RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(T.Add(AccessLifetime).UtcDateTime, Read(result.Value.AccessToken).ValidTo);
        Assert.Equal(T.Add(AccessLifetime), Cookie(CookieNames.AccessToken).Expires);
    }

    [Fact]
    public async Task Refresh_NearDeadline_CapsJwtAndPersistentCookieAtFamilyDeadline()
    {
        _timeProvider.SetUtcNow(T.AddMilliseconds(300));
        var deadline = At(1_800_700);
        var sessionId = await SeedTokenAsync(deadline);

        var result = await CreateSut().RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.True(result.IsSuccess);
        var jwt = Read(result.Value.AccessToken);
        Assert.Equal(T.AddSeconds(1_800).UtcDateTime, jwt.ValidTo);
        Assert.Equal(sessionId.ToString(), jwt.Claims.Single(c => c.Type == JwtRegisteredClaimNames.Sid).Value);
        Assert.Equal(T.AddSeconds(1_800), Cookie(CookieNames.AccessToken).Expires);
        Assert.Equal(T.AddSeconds(1_800), Cookie(CookieNames.RefreshToken).Expires);
        var successor = (await ReadTokensAsync()).Single(t => t.Token == HashHelper.Sha256(result.Value.RefreshToken));
        Assert.Equal(deadline, successor.ExpiredAt);
    }

    [Fact]
    public async Task Refresh_NonPersistentNearDeadline_CapsJwtAndKeepsSessionCookies()
    {
        _timeProvider.SetUtcNow(T.AddMilliseconds(300));
        await SeedTokenAsync(At(600_250), isPersistent: false);

        var result = await CreateSut().RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(T.AddSeconds(600).UtcDateTime, Read(result.Value.AccessToken).ValidTo);
        Assert.Null(Cookie(CookieNames.AccessToken).Expires);
        Assert.Null(Cookie(CookieNames.RefreshToken).Expires);
    }

    [Fact]
    public async Task Refresh_GraceSiblingNearDeadline_CapsJwtAndPersistentCookieAtFamilyDeadline()
    {
        _timeProvider.SetUtcNow(T.AddMilliseconds(300));
        var deadline = At(600_250);
        await SeedTokenAsync(deadline, usedAt: T.AddSeconds(-5).UtcDateTime);

        var result = await CreateSut().RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(T.AddSeconds(600).UtcDateTime, Read(result.Value.AccessToken).ValidTo);
        Assert.Equal(T.AddSeconds(600), Cookie(CookieNames.AccessToken).Expires);
        var sibling = (await ReadTokensAsync()).Single(t => t.Token == HashHelper.Sha256(result.Value.RefreshToken));
        Assert.Equal(deadline, sibling.ExpiredAt);
        AssertNoRevocation();
    }

    [Fact]
    public async Task Refresh_LegacyFamilyNearDeadline_CapsJwtWithoutInventingSession()
    {
        _timeProvider.SetUtcNow(T.AddMilliseconds(300));
        await SeedTokenAsync(At(900_500), legacy: true);

        var result = await CreateSut().RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.True(result.IsSuccess);
        var jwt = Read(result.Value.AccessToken);
        Assert.Equal(T.AddSeconds(900).UtcDateTime, jwt.ValidTo);
        Assert.DoesNotContain(jwt.Claims, c => c.Type == JwtRegisteredClaimNames.Sid);
        Assert.Equal(T.AddSeconds(900), Cookie(CookieNames.AccessToken).Expires);
    }

    [Fact]
    public async Task Refresh_UnderOneSecondLeftButLaterSecondExists_IssuesOneSecondToken()
    {
        _timeProvider.SetUtcNow(T.AddMilliseconds(300));
        await SeedTokenAsync(At(1_200));

        var result = await CreateSut().RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(T.AddSeconds(1).UtcDateTime, Read(result.Value.AccessToken).ValidTo);
        Assert.Equal(T.AddSeconds(1), Cookie(CookieNames.AccessToken).Expires);
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(500, 500, false)]
    [InlineData(300, 900, false)]
    [InlineData(700, 200, false)]
    [InlineData(0, 0, true)]
    [InlineData(500, 500, true)]
    [InlineData(300, 900, true)]
    [InlineData(700, 200, true)]
    public async Task Refresh_AtOrEffectivelyPastDeadline_RejectsAsExpiredWithoutTheftHandling(
        int nowMs, int deadlineMs, bool graceSibling)
    {
        _timeProvider.SetUtcNow(T.AddMilliseconds(nowMs));
        await SeedTokenAsync(At(deadlineMs), usedAt: graceSibling ? T.AddSeconds(-5).UtcDateTime : null);

        var result = await CreateSut().RefreshTokenAsync(PresentedToken, true, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
        Assert.Equal(ErrorMessages.Auth.TokenExpired, result.Error);
        AssertNoRevocation();
        var token = Assert.Single(await ReadTokensAsync());
        Assert.Equal(0, token.ReissueCount);
        Assert.Equal(graceSibling, token.IsUsed);
        Assert.Equal(!graceSibling, token.IsInvalidated);
        Assert.Equal(DateTimeOffset.UnixEpoch, Cookie(CookieNames.AccessToken).Expires);
        Assert.Equal(DateTimeOffset.UnixEpoch, Cookie(CookieNames.RefreshToken).Expires);
    }

    #endregion

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refresh_ConcurrentClaim_RechecksFamilyDeadlineAfterLosingRace(bool reachDeadline)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var setup = database.CreateContext();
        setup.Users.Add(_user);
        await setup.SaveChangesAsync();
        var signIn = await CreateSut(setup).GenerateTokensAsync(_user, useCookies: false, rememberMe: true);
        Assert.NotNull(signIn);
        var deadline = T.Add(PersistentLifetime);
        _timeProvider.SetUtcNow(deadline.AddSeconds(-2));

        // Both tabs read the unused parent. Let the other tab commit first, then move the clock
        // before the losing tab reloads the used parent and decides whether to issue a sibling.
        var race = new RunOnceBeforeSaveInterceptor(
            db => db.ChangeTracker.Entries<RefreshToken>().Any(e => e.State == EntityState.Modified),
            async () =>
            {
                await using var winner = database.CreateContext();
                var firstTab = new DefaultHttpContext();
                var result = await CreateSut(winner, firstTab).RefreshTokenAsync(signIn.RefreshToken, true, CancellationToken.None);
                Assert.True(result.IsSuccess);
                Assert.Equal(deadline.UtcDateTime, Read(result.Value.AccessToken).ValidTo);
                Assert.Equal(deadline, Cookie(CookieNames.AccessToken, firstTab).Expires);
                _timeProvider.SetUtcNow(reachDeadline ? deadline : deadline.AddSeconds(-1));
            });
        await using var loser = database.CreateContext(race);
        var second = await CreateSut(loser).RefreshTokenAsync(signIn.RefreshToken, true, CancellationToken.None);
        Assert.True(race.Ran);
        if (reachDeadline)
        {
            Assert.False(second.IsSuccess);
            Assert.Equal(ErrorMessages.Auth.TokenExpired, second.Error);
            Assert.Equal(DateTimeOffset.UnixEpoch, Cookie(CookieNames.AccessToken).Expires);
        }
        else
        {
            Assert.True(second.IsSuccess);
            Assert.Equal(deadline.UtcDateTime, Read(second.Value.AccessToken).ValidTo);
            Assert.Equal(deadline, Cookie(CookieNames.AccessToken).Expires);
        }

        await using var read = database.CreateContext();
        var tokens = await read.RefreshTokens.ToListAsync();
        Assert.Equal(reachDeadline ? 2 : 3, tokens.Count);
        Assert.Equal(reachDeadline ? 0 : 1, tokens.Single(t => t.IsUsed).ReissueCount);
        Assert.All(tokens, token => Assert.Equal(deadline.UtcDateTime, token.ExpiredAt));
        Assert.Null((await read.Set<UserSession>().SingleAsync()).RevokedAt);
        Assert.Equal(OriginalStamp, (await read.Users.SingleAsync()).SecurityStamp);
    }

    #region Validation

    /// <summary>
    /// Pins the registered lifetime validation the cap relies on: no clock skew, so a token is rejected the moment
    /// its <c>exp</c> (never later than the family deadline) has passed, instead of up to five minutes after.
    /// </summary>
    [Fact]
    public void RegisteredValidation_ValidatesLifetimeWithoutClockSkew()
    {
        var parameters = RegisteredValidationParameters();

        Assert.True(parameters.ValidateLifetime);
        Assert.Equal(TimeSpan.Zero, parameters.ClockSkew);
    }

    #endregion

    private static DateTime At(int milliseconds) => T.AddMilliseconds(milliseconds).UtcDateTime;

    private static Microsoft.IdentityModel.Tokens.TokenValidationParameters RegisteredValidationParameters()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authentication:Jwt:Key"] = SigningKey,
            ["Authentication:Jwt:Issuer"] = "test-issuer",
            ["Authentication:Jwt:Audience"] = "test-audience"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddIdentity<MyProjectDbContext>(configuration);
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(JwtBearerDefaults.AuthenticationScheme).TokenValidationParameters;
    }

    private MyProjectDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseInMemoryDatabase(_databaseName, _databaseRoot)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        var context = new MyProjectDbContext(options);
        _contexts.Add(context);
        return context;
    }

    private TokenSessionService CreateSut(MyProjectDbContext? dbContext = null, HttpContext? tab = null)
    {
        var authOptions = Options.Create(new AuthenticationOptions
        {
            Jwt = new AuthenticationOptions.JwtOptions
            {
                Key = SigningKey,
                Issuer = "test-issuer",
                Audience = "test-audience",
                AccessTokenLifetime = AccessLifetime,
                RefreshToken = new AuthenticationOptions.JwtOptions.RefreshTokenOptions
                {
                    SessionLifetime = SessionLifetime,
                    PersistentLifetime = PersistentLifetime,
                    ReuseGracePeriod = TimeSpan.FromSeconds(30)
                }
            }
        });
        dbContext ??= CreateContext();
        // Nested requests in the race test need independent accessors. HttpContextAccessor shares AsyncLocal state.
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(tab ?? _httpContext);

        return new TokenSessionService(
            new JwtTokenProvider(new RoleAuthorityResolver(dbContext), authOptions),
            _timeProvider,
            new CookieService(accessor),
            Substitute.For<HybridCache>(),
            authOptions,
            dbContext,
            NullLogger<TokenSessionService>.Instance,
            new AuthenticationMetrics(_meterFactory));
    }

    private async Task<Guid> SeedTokenAsync(
        DateTime expiredAt, DateTime? usedAt = null, bool isPersistent = true, bool legacy = false)
    {
        await using var seed = CreateContext();
        var id = Guid.NewGuid();
        seed.RefreshTokens.Add(new RefreshToken
        {
            Id = id,
            SessionId = legacy ? null : id,
            Token = HashHelper.Sha256(PresentedToken),
            UserId = _user.Id,
            CreatedAt = T.AddHours(-1).UtcDateTime,
            ExpiredAt = expiredAt,
            IsUsed = usedAt is not null,
            UsedAt = usedAt,
            IsPersistent = isPersistent
        });
        await seed.SaveChangesAsync();
        return id;
    }

    private async Task<List<RefreshToken>> ReadTokensAsync()
    {
        await using var read = CreateContext();
        return await read.RefreshTokens.AsNoTracking().ToListAsync();
    }

    private void AssertNoRevocation()
    {
        Assert.Empty(_reuseDetections.GetMeasurementSnapshot());
        using var read = CreateContext();
        Assert.Equal(OriginalStamp, read.Users.AsNoTracking().Single(u => u.Id == _user.Id).SecurityStamp);
    }

    private static JwtSecurityToken Read(string token) => new JwtSecurityTokenHandler().ReadJwtToken(token);

    /// <summary>The last <c>Set-Cookie</c> header written for <paramref name="name"/>.</summary>
    private SetCookieHeaderValue Cookie(string name, HttpContext? tab = null) =>
        SetCookieHeaderValue.ParseList((tab ?? _httpContext).Response.Headers.SetCookie.OfType<string>().ToList())
            .Last(c => c.Name.Value == name);
}
