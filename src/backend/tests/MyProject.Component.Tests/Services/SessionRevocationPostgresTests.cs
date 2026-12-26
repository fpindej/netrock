using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Caching.Constants;
using MyProject.Application.Cookies;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Telemetry;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Account-wide session revocation marks the account's <see cref="UserSession"/> records, against a real PostgreSQL
/// database: only that account's records, once, whatever their tokens' state, through failures of the other steps,
/// and without leaving a live refresh token in a revoked record when a sign-in or another revocation overlaps it.
/// </summary>
public sealed class SessionRevocationPostgresTests : IDisposable
{
    private const string Stamp = "original-stamp";
    private const string SessionUpdate = "UPDATE auth.\"Sessions\"";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly HybridCache _cache = Substitute.For<HybridCache>();
    private readonly TestMeterFactory _meterFactory = new();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _otherUserId = Guid.NewGuid();

    public void Dispose() => _meterFactory.Dispose();

    private DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

    [PostgresFact]
    public async Task RevokeUserSessions_MarksEveryRecordOfTheAccountAndNoOther()
    {
        await using var database = await CreateDatabaseAsync();
        var live = await SeedFamilyAsync(database, _userId);
        var withoutTokens = await SeedSessionAsync(database, _userId);
        var deadTokens = await SeedFamilyAsync(database, _userId, invalidated: true);
        var expired = await SeedSessionAsync(database, _userId, expiresAt: UtcNow.AddMinutes(-5));
        var otherLive = await SeedFamilyAsync(database, _otherUserId);

        await RevokeAsync(database);

        await using var verify = database.CreateContext();
        foreach (var id in new[] { live, withoutTokens, deadTokens, expired })
        {
            Assert.Equal(UtcNow, (await verify.Set<UserSession>().SingleAsync(s => s.Id == id)).RevokedAt);
        }

        Assert.Null((await verify.Set<UserSession>().SingleAsync(s => s.Id == otherLive)).RevokedAt);
        Assert.False((await verify.RefreshTokens.SingleAsync(t => t.SessionId == otherLive)).IsInvalidated);
        Assert.Equal(Stamp, (await verify.Users.SingleAsync(u => u.Id == _otherUserId)).SecurityStamp);
        Assert.Empty(await verify.RefreshTokens.Where(t => t.UserId == _userId && !t.IsInvalidated).ToListAsync());
    }

    [PostgresFact]
    public async Task RevokeUserSessions_Repeated_KeepsTheFirstTimeAndMarksOnlyNewSessionsLater()
    {
        await using var database = await CreateDatabaseAsync();
        var first = await SeedFamilyAsync(database, _userId);
        var firstRevokedAt = UtcNow;
        await RevokeAsync(database);

        _clock.Advance(TimeSpan.FromMinutes(10));
        var second = await SeedFamilyAsync(database, _userId);
        await RevokeAsync(database);
        _clock.Advance(TimeSpan.FromMinutes(10));
        await RevokeAsync(database);

        await using var verify = database.CreateContext();
        Assert.Equal(firstRevokedAt, (await verify.Set<UserSession>().SingleAsync(s => s.Id == first)).RevokedAt);
        Assert.Equal(firstRevokedAt.AddMinutes(10),
            (await verify.Set<UserSession>().SingleAsync(s => s.Id == second)).RevokedAt);
        Assert.Empty(await verify.RefreshTokens.Where(t => t.UserId == _userId && !t.IsInvalidated).ToListAsync());
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevokeUserSessions_LegacyFamiliesWithoutARecord_InvalidateTokensAndWriteNoRecord(bool nullSessionId)
    {
        await using var database = await CreateDatabaseAsync();
        await using (var seed = database.CreateContext())
        {
            seed.RefreshTokens.Add(NewToken(_userId, nullSessionId ? null : Guid.NewGuid()));
            await seed.SaveChangesAsync();
        }

        await RevokeAsync(database);

        await using var verify = database.CreateContext();
        Assert.Empty(await verify.Set<UserSession>().Where(s => s.UserId == _userId).ToListAsync());
        Assert.True((await verify.RefreshTokens.SingleAsync(t => t.UserId == _userId)).IsInvalidated);
    }

    [PostgresFact]
    public async Task RevokeUserSessions_SignInCommitsJustBeforeTheSecondPassMarksSessions_LeavesNoLiveTokenAndRotatesAgain()
    {
        await using var database = await CreateDatabaseAsync();
        await SeedFamilyAsync(database, _userId);
        Guid signedIn = default;
        // A sign-in that authenticated after the first rotation commits after the second pass invalidated tokens,
        // but before it marks sessions: its record is marked, so its token must not stay live.
        var step = new BeforeNonQuery(SessionUpdate, occurrence: 2, async () =>
        {
            signedIn = await SeedFamilyAsync(database, _userId);
        });

        await RevokeAsync(database, step);

        Assert.True(step.Ran);
        await using var verify = database.CreateContext();
        Assert.Equal(UtcNow, (await verify.Set<UserSession>().SingleAsync(s => s.Id == signedIn)).RevokedAt);
        Assert.True((await verify.RefreshTokens.SingleAsync(t => t.SessionId == signedIn)).IsInvalidated);
        // Its access token may already carry the first rotated stamp, so the stamp rotates once more
        await _cache.Received(2).RemoveAsync(CacheKeys.SecurityStamp(_userId), CancellationToken.None);
    }

    [PostgresFact]
    public async Task RevokeUserSessions_SignInCommitsAfterTheSecondPass_StaysLive()
    {
        await using var database = await CreateDatabaseAsync();
        await SeedFamilyAsync(database, _userId);
        await RevokeAsync(database);

        // A sign-in after the revocation completed is a new, legitimate session
        var signedIn = await SeedFamilyAsync(database, _userId);

        await using var verify = database.CreateContext();
        Assert.Null((await verify.Set<UserSession>().SingleAsync(s => s.Id == signedIn)).RevokedAt);
        Assert.False((await verify.RefreshTokens.SingleAsync(t => t.SessionId == signedIn)).IsInvalidated);
    }

    [PostgresFact]
    public async Task RevokeUserSessions_SessionUpdateFailsOnce_StillRotatesAndTheSecondPassMarks()
    {
        await using var database = await CreateDatabaseAsync();
        var session = await SeedFamilyAsync(database, _userId);
        var failure = new BeforeNonQuery(SessionUpdate, occurrence: 1,
            () => throw new InvalidOperationException("simulated session record failure"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => RevokeAsync(database, failure));

        Assert.True(failure.Ran);
        await using var verify = database.CreateContext();
        Assert.NotEqual(Stamp, (await verify.Users.SingleAsync(u => u.Id == _userId)).SecurityStamp);
        Assert.Equal(UtcNow, (await verify.Set<UserSession>().SingleAsync(s => s.Id == session)).RevokedAt);
        Assert.True((await verify.RefreshTokens.SingleAsync(t => t.UserId == _userId)).IsInvalidated);
        Assert.True((await verify.TwoFactorChallenges.SingleAsync()).IsUsed);
    }

    [PostgresFact]
    public async Task RevokeUserSessions_TokenInvalidationFails_StillMarksSessionsAndRotates()
    {
        await using var database = await CreateDatabaseAsync();
        var session = await SeedFamilyAsync(database, _userId);
        var failure = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<RefreshToken>().Any(e => e.State == EntityState.Modified),
            () => throw new InvalidOperationException("simulated token failure"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => RevokeAsync(database, failure));

        Assert.True(failure.Ran);
        await using var verify = database.CreateContext();
        Assert.NotEqual(Stamp, (await verify.Users.SingleAsync(u => u.Id == _userId)).SecurityStamp);
        Assert.Equal(UtcNow, (await verify.Set<UserSession>().SingleAsync(s => s.Id == session)).RevokedAt);
        Assert.True((await verify.RefreshTokens.SingleAsync(t => t.UserId == _userId)).IsInvalidated);
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevokeUserSessions_WaitsForAnotherUncommittedRevocationOfTheRecord(bool otherCommits)
    {
        await using var database = await CreateDatabaseAsync();
        var session = await SeedSessionAsync(database, _userId);
        var otherRevokedAt = UtcNow.AddMinutes(-1);
        var held = await UncommittedWrite.HoldAsync(database,
            """UPDATE auth."Sessions" SET "RevokedAt" = @at WHERE "Id" = @id""", ("at", otherRevokedAt), ("id", session));
        var revocation = RevokeAsync(database);
        try
        {
            await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
            Assert.False(revocation.IsCompleted);

            if (otherCommits)
            {
                await held.CommitAsync();
            }
        }
        finally
        {
            await held.DisposeAsync();
        }

        await revocation.WaitAsync(Timeout);

        // The first committed revocation keeps its time; a rolled-back one leaves the record to this revocation
        await using var verify = database.CreateContext();
        Assert.Equal(otherCommits ? otherRevokedAt : UtcNow,
            (await verify.Set<UserSession>().SingleAsync(s => s.Id == session)).RevokedAt);
    }

    [PostgresFact]
    public async Task RevokeUserSessions_ConcurrentRevocationsAndSignIns_NeverLeaveALiveTokenInARevokedRecord()
    {
        // A smoke test of the invariants under real contention; the interleavings that matter are pinned
        // deterministically by the BeforeNonQuery and UncommittedWrite tests above.
        await using var database = await CreateDatabaseAsync();
        var before = new[] { await SeedFamilyAsync(database, _userId), await SeedFamilyAsync(database, _userId) };
        await using var earlier = database.CreateContext();
        var stale = await earlier.Users.SingleAsync(u => u.Id == _userId);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task RevokeTogetherAsync()
        {
            await start.Task;
            await RevokeAsync(database);
        }

        async Task<bool> SignInAsync(MyProjectDbContext context, ApplicationUser? user = null)
        {
            await start.Task;
            user ??= await context.Users.SingleAsync(u => u.Id == _userId);
            return await context.TrySaveIssuedAsync(user, NewToken(_userId, Guid.NewGuid()), _clock.GetUtcNow());
        }

        await using var concurrent = database.CreateContext();
        var signIns = Task.WhenAll(SignInAsync(earlier, stale), SignInAsync(concurrent));
        var revocations = Task.WhenAll(RevokeTogetherAsync(), RevokeTogetherAsync());
        start.SetResult();
        await Task.WhenAll(revocations, signIns).WaitAsync(Timeout);
        var handedOut = (await signIns).Count(issued => issued);

        await using var verify = database.CreateContext();
        var sessions = await verify.Set<UserSession>().Where(s => s.UserId == _userId).ToListAsync();
        Assert.All(sessions.Where(s => before.Contains(s.Id)), s => Assert.NotNull(s.RevokedAt));
        var revoked = sessions.Where(s => s.RevokedAt != null).Select(s => (Guid?)s.Id).ToList();
        Assert.Empty(await verify.RefreshTokens
            .Where(t => !t.IsInvalidated && revoked.Contains(t.SessionId)).ToListAsync());
        // A sign-in that was handed its token has a record, and an unmarked record still has a live token
        Assert.Equal(handedOut, sessions.Count - before.Length);
        foreach (var open in sessions.Where(s => s.RevokedAt == null))
        {
            Assert.False((await verify.RefreshTokens.SingleAsync(t => t.SessionId == open.Id)).IsInvalidated);
        }
    }

    [PostgresTheory]
    [InlineData(3600, 0, false, "reuse")]
    [InlineData(60, 0, true, "reuse")]
    [InlineData(5, TokenSessionService.MaxReissuesPerToken, true, "reissue_cap")]
    public async Task Refresh_ReuseRevokesAllAccountSessionsEvenAfterExpiry(
        int secondsSinceUse, int reissues, bool expired, string reason)
    {
        using var detections = new MetricCollector<long>(_meterFactory, "MyProject", "myproject.auth.refresh_token.reuse_detected");
        await using var database = await CreateDatabaseAsync();
        var other = await SeedFamilyAsync(database, _userId);
        var replayed = Guid.NewGuid();
        await using (var seed = database.CreateContext())
        {
            var token = NewToken(_userId, replayed, "replayed");
            token.CreatedAt = UtcNow.AddHours(-2);
            if (expired)
            {
                token.ExpiredAt = UtcNow.AddSeconds(-1);
            }

            seed.Add(NewSession(_userId, replayed, token.ExpiredAt));
            token.IsUsed = true;
            token.UsedAt = UtcNow.AddSeconds(-secondsSinceUse);
            token.ReissueCount = reissues;
            seed.RefreshTokens.Add(token);
            await seed.SaveChangesAsync();
        }

        await using var context = database.CreateContext();
        var result = await CreateTokenSessionService(context).RefreshTokenAsync("replayed", false, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenReused, result.Error);
        var measurement = Assert.Single(detections.GetMeasurementSnapshot());
        Assert.Equal(1, measurement.Value);
        Assert.Equal(reason, Assert.Single(measurement.Tags, tag => tag.Key == "reason").Value);
        await using var verify = database.CreateContext();
        Assert.NotEqual(Stamp, (await verify.Users.SingleAsync(u => u.Id == _userId)).SecurityStamp);
        Assert.False(await verify.RefreshTokens.AnyAsync(t => t.UserId == _userId && !t.IsInvalidated));
        Assert.Equal(UtcNow, (await verify.Set<UserSession>().SingleAsync(s => s.Id == replayed)).RevokedAt);
        Assert.Equal(UtcNow, (await verify.Set<UserSession>().SingleAsync(s => s.Id == other)).RevokedAt);
        Assert.Null((await verify.Set<UserSession>().SingleAsync(s => s.UserId == _otherUserId)).RevokedAt);
    }

    private async Task RevokeAsync(IdentityPostgresDatabase database, params IInterceptor[] interceptors)
    {
        await using var context = interceptors.Length == 0 ? database.CreateContext() : database.CreateContext(interceptors);
        await context.RevokeUserSessionsAsync(_userId, _cache, _clock, NullLogger.Instance);
    }

    /// <summary>
    /// Stores the account with an open two-factor challenge, and another account with one live session.
    /// </summary>
    private async Task<IdentityPostgresDatabase> CreateDatabaseAsync()
    {
        var database = await IdentityPostgresDatabase.CreateAsync();
        await using var seed = database.CreateContext();
        seed.Users.AddRange(
            new ApplicationUser { Id = _userId, UserName = "member", SecurityStamp = Stamp },
            new ApplicationUser { Id = _otherUserId, UserName = "other", SecurityStamp = Stamp });
        seed.TwoFactorChallenges.Add(new TwoFactorChallenge
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256("challenge"),
            UserId = _userId,
            CreatedAt = UtcNow,
            ExpiresAt = UtcNow.AddMinutes(5)
        });
        await seed.SaveChangesAsync();
        await SeedFamilyAsync(database, _otherUserId);
        return database;
    }

    /// <summary>Stores a session record with one refresh token, committed on its own like a sign-in.</summary>
    private async Task<Guid> SeedFamilyAsync(IdentityPostgresDatabase database, Guid userId, bool invalidated = false)
    {
        var sessionId = Guid.NewGuid();
        await using var seed = database.CreateContext();
        seed.Add(NewSession(userId, sessionId));
        var token = NewToken(userId, sessionId);
        token.IsInvalidated = invalidated;
        seed.RefreshTokens.Add(token);
        await seed.SaveChangesAsync();
        return sessionId;
    }

    private async Task<Guid> SeedSessionAsync(IdentityPostgresDatabase database, Guid userId, DateTime? expiresAt = null)
    {
        var sessionId = Guid.NewGuid();
        await using var seed = database.CreateContext();
        seed.Add(NewSession(userId, sessionId, expiresAt));
        await seed.SaveChangesAsync();
        return sessionId;
    }

    private UserSession NewSession(Guid userId, Guid sessionId, DateTime? expiresAt = null) => new()
    {
        Id = sessionId,
        UserId = userId,
        CreatedAt = (expiresAt ?? UtcNow.AddDays(7)).AddDays(-7),
        ExpiresAt = expiresAt ?? UtcNow.AddDays(7),
        IsPersistent = false
    };

    private RefreshToken NewToken(Guid userId, Guid? sessionId, string? plain = null) => new()
    {
        Id = Guid.NewGuid(),
        Token = HashHelper.Sha256(plain ?? Guid.NewGuid().ToString()),
        UserId = userId,
        CreatedAt = UtcNow,
        ExpiredAt = UtcNow.AddDays(7),
        SessionId = sessionId
    };

    private TokenSessionService CreateTokenSessionService(MyProjectDbContext context)
    {
        var tokenProvider = Substitute.For<ITokenProvider>();
        tokenProvider.GenerateAccessToken(Arg.Any<ApplicationUser>(), Arg.Any<Guid?>(), Arg.Any<AccessTokenWindow>()).Returns("access");
        tokenProvider.GenerateRefreshToken().Returns(_ => Guid.NewGuid().ToString("N"));
        var options = new AuthenticationOptions
        {
            Jwt = new AuthenticationOptions.JwtOptions
            {
                Key = "ThisIsATestSigningKeyThatIsAtLeast64CharactersLongForTestFixtures!",
                Issuer = "test-issuer",
                Audience = "test-audience"
            }
        };

        return new TokenSessionService(tokenProvider, _clock, Substitute.For<ICookieService>(), _cache,
            Options.Create(options), context, NullLogger<TokenSessionService>.Instance,
            new AuthenticationMetrics(_meterFactory));
    }

    /// <summary>
    /// Runs a step right before the <paramref name="occurrence"/>-th non-query command whose text contains
    /// <paramref name="commandText"/> (bulk updates run as non-queries). The step may throw to fail that command.
    /// </summary>
    private sealed class BeforeNonQuery(string commandText, int occurrence, Func<Task> step) : DbCommandInterceptor
    {
        private int _seen;

        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains(commandText, StringComparison.Ordinal) && ++_seen == occurrence)
            {
                Ran = true;
                await step();
            }

            return result;
        }
    }
}
