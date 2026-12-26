using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Cookies;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Telemetry;
using Npgsql;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// A sign-in saves its <see cref="UserSession"/> atomically with the family's first refresh token, and a failed sign-in
/// must never hand out credentials. Refresh never writes the table, so families issued before it existed keep working.
/// </summary>
public sealed class SessionPersistencePostgresTests : IDisposable
{
    private const string Stamp = "original-stamp";

    private readonly FakeTimeProvider _timeProvider = new(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly TestMeterFactory _meterFactory = new();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly AuthenticationOptions _options = new()
    {
        Jwt = new AuthenticationOptions.JwtOptions
        {
            Key = "ThisIsATestSigningKeyThatIsAtLeast64CharactersLongForTestFixtures!",
            Issuer = "test-issuer",
            Audience = "test-audience"
        }
    };

    public void Dispose() => _meterFactory.Dispose();

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenerateTokens_SavesOneSessionMatchingTheFamily(bool rememberMe)
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = database.CreateContext();

        var tokens = await CreateSut(context).GenerateTokensAsync(await ReadUserAsync(context), false, rememberMe);

        Assert.NotNull(tokens);
        await using var read = database.CreateContext();
        var token = await read.RefreshTokens.SingleAsync();
        var session = await read.Set<UserSession>().SingleAsync();
        Assert.Equal(token.SessionId, session.Id);
        Assert.Equal(_userId, session.UserId);
        Assert.Equal(_timeProvider.GetUtcNow().UtcDateTime, session.CreatedAt);
        Assert.Equal(token.CreatedAt, session.CreatedAt);
        Assert.Equal(token.ExpiredAt, session.ExpiresAt);
        Assert.Equal(rememberMe, session.IsPersistent);
        Assert.Null(session.RevokedAt);
    }

    [PostgresFact]
    public async Task DeletingTheUser_CascadesToTheSession()
    {
        await using var database = await CreateDatabaseAsync();
        await using (var context = database.CreateContext())
        {
            Assert.NotNull(await CreateSut(context).GenerateTokensAsync(await ReadUserAsync(context), false, false));
        }

        await using var write = database.CreateContext();
        await write.Users.Where(u => u.Id == _userId).ExecuteDeleteAsync();

        Assert.Empty(await write.Set<UserSession>().ToListAsync());
    }

    [PostgresFact]
    public async Task GenerateTokens_StampRotatedBeforeTheSave_LeavesNoSession()
    {
        await using var database = await CreateDatabaseAsync();
        var interceptor = new RunOnceBeforeSaveInterceptor(HasAddedSession,
            () => RotateStampAsync(database, invalidateTokens: false));
        await using var context = database.CreateContext(interceptor);

        var tokens = await CreateSut(context).GenerateTokensAsync(await ReadUserAsync(context), false, false);

        Assert.True(interceptor.Ran);
        Assert.Null(tokens);
        await AssertNothingIssuedAsync(database);
    }

    [PostgresFact]
    public async Task GenerateTokens_RevokedAfterTheSave_RemovesTheSessionAlthoughTheTokenWasInvalidated()
    {
        await using var database = await CreateDatabaseAsync();
        var interceptor = new RunOnceAfterSaveInterceptor(() => RotateStampAsync(database, invalidateTokens: true));
        await using var context = database.CreateContext(interceptor);

        var tokens = await CreateSut(context).GenerateTokensAsync(await ReadUserAsync(context), false, false);

        Assert.True(interceptor.Ran);
        Assert.Null(tokens);
        await using var read = database.CreateContext();
        Assert.Empty(await read.Set<UserSession>().ToListAsync());
        // The removal skipped the token the revocation had already invalidated; it stays dead.
        Assert.True((await read.RefreshTokens.SingleAsync()).IsInvalidated);
    }

    [PostgresFact]
    public async Task GenerateTokens_UserDeletedBeforeTheSave_LeavesNoSession()
    {
        await using var database = await CreateDatabaseAsync();
        var interceptor = new RunOnceBeforeSaveInterceptor(HasAddedSession, async () =>
        {
            await using var other = database.CreateContext();
            await other.Users.Where(u => u.Id == _userId).ExecuteDeleteAsync();
        });
        await using var context = database.CreateContext(interceptor);

        var tokens = await CreateSut(context).GenerateTokensAsync(await ReadUserAsync(context), false, false);

        Assert.True(interceptor.Ran);
        Assert.Null(tokens);
        await AssertNothingIssuedAsync(database);
    }

    [PostgresFact]
    public async Task GenerateTokens_UserDeletedAfterTheSave_IsRejectedWithoutError()
    {
        await using var database = await CreateDatabaseAsync();
        var interceptor = new RunOnceAfterSaveInterceptor(async () =>
        {
            await using var other = database.CreateContext();
            await other.Users.Where(u => u.Id == _userId).ExecuteDeleteAsync();
        });
        await using var context = database.CreateContext(interceptor);

        var tokens = await CreateSut(context).GenerateTokensAsync(await ReadUserAsync(context), false, false);

        Assert.True(interceptor.Ran);
        Assert.Null(tokens);
        await AssertNothingIssuedAsync(database);
    }

    [PostgresFact]
    public async Task GenerateTokens_CommitAcknowledgementLost_ReturnsTheOneCommittedPair()
    {
        await using var database = await CreateDatabaseAsync();
        var interceptor = new FailFirstCommitAfterSuccessInterceptor();
        await using var context = database.CreateContext(interceptor);
        var user = await ReadUserAsync(context);

        var issued = await CreateSut(context).GenerateTokensAsync(user, false, false);

        Assert.True(interceptor.Fired);
        Assert.NotNull(issued);
        await using var verify = database.CreateContext();
        var token = await verify.RefreshTokens.SingleAsync();
        Assert.Equal(HashHelper.Sha256(issued.RefreshToken), token.Token);
        Assert.Equal(token.SessionId, (await verify.Set<UserSession>().SingleAsync()).Id);
    }

    [PostgresFact]
    public async Task GenerateTokens_RevokedBetweenCommitAndReplay_RejectsWithoutReturningCredentials()
    {
        await using var database = await CreateDatabaseAsync();
        var interceptor = new FailFirstCommitAfterSuccessInterceptor(() => RotateStampAsync(database, invalidateTokens: true));
        await using var context = database.CreateContext(interceptor);

        var issued = await CreateSut(context).GenerateTokensAsync(await ReadUserAsync(context), false, false);

        Assert.True(interceptor.Fired);
        Assert.Null(issued);
        await using var verify = database.CreateContext();
        Assert.True((await verify.RefreshTokens.SingleAsync()).IsInvalidated);
        Assert.False(context.ChangeTracker.HasChanges());
    }

    [PostgresFact]
    public async Task GenerateTokens_LockedAfterSaveWithoutStampChange_RemovesBothRows()
    {
        await using var database = await CreateDatabaseAsync();
        var interceptor = new RunOnceAfterSaveInterceptor(async () =>
        {
            await using var other = database.CreateContext();
            var until = _timeProvider.GetUtcNow().AddMinutes(5);
            await other.Users.Where(u => u.Id == _userId).ExecuteUpdateAsync(s => s
                .SetProperty(u => u.LockoutEnabled, true)
                .SetProperty(u => u.LockoutEnd, until));
        });
        await using var context = database.CreateContext(interceptor);

        var issued = await CreateSut(context).GenerateTokensAsync(await ReadUserAsync(context), false, false);

        Assert.True(interceptor.Ran);
        Assert.Null(issued);
        await AssertNothingIssuedAsync(database);
    }

    [PostgresFact]
    public async Task Issue_ForAnotherAccount_RejectsBeforeTrackingAnyRows()
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = database.CreateContext();
        var user = await ReadUserAsync(context);
        var otherId = Guid.NewGuid();
        var now = _timeProvider.GetUtcNow();
        var token = new RefreshToken { UserId = otherId, SessionId = Guid.NewGuid() };
        var challenge = new TwoFactorChallenge { UserId = otherId };

        await Assert.ThrowsAsync<ArgumentException>(() => context.TrySaveIssuedAsync(user, token, now));
        await Assert.ThrowsAsync<ArgumentException>(() => context.TrySaveIssuedAsync(user, challenge, now));

        Assert.False(context.ChangeTracker.HasChanges());
        await AssertNothingIssuedAsync(database);
    }

    [PostgresFact]
    public async Task GenerateTokens_ConflictingSessionId_DoesNotRemoveAnotherAccountsSession()
    {
        await using var database = await CreateDatabaseAsync();
        var otherId = Guid.NewGuid();
        var existingId = Guid.NewGuid();
        await using var seed = database.CreateContext();
        seed.Users.Add(new ApplicationUser { Id = otherId, UserName = "other" });
        seed.Add(new UserSession
        {
            Id = existingId,
            UserId = otherId,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime,
            ExpiresAt = _timeProvider.GetUtcNow().AddDays(1).UtcDateTime,
            IsPersistent = false
        });
        await seed.SaveChangesAsync();
        await using var context = database.CreateContext();
        var user = await ReadUserAsync(context);
        var token = new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            SessionId = existingId,
            Token = HashHelper.Sha256("new-token"),
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime,
            ExpiredAt = _timeProvider.GetUtcNow().AddDays(1).UtcDateTime
        };

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            context.TrySaveIssuedAsync(user, token, _timeProvider.GetUtcNow()));

        Assert.False(context.ChangeTracker.HasChanges());
        await using var verify = database.CreateContext();
        Assert.Empty(await verify.RefreshTokens.ToListAsync());
        Assert.Equal(otherId, (await verify.Set<UserSession>().SingleAsync()).UserId);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refresh_FamilyWithoutSessionRecord_RotatesWithoutWritingSessions(bool legacyNullSessionId)
    {
        await using var database = await CreateDatabaseAsync();
        Guid? sessionId = legacyNullSessionId ? null : Guid.NewGuid();
        await using (var seed = database.CreateContext())
        {
            seed.RefreshTokens.Add(new RefreshToken
            {
                Id = Guid.NewGuid(),
                SessionId = sessionId,
                Token = HashHelper.Sha256("pre-table"),
                UserId = _userId,
                CreatedAt = _timeProvider.GetUtcNow().UtcDateTime.AddHours(-1),
                ExpiredAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(1)
            });
            await seed.SaveChangesAsync();
        }

        await using var context = database.CreateContext();
        var result = await CreateSut(context).RefreshTokenAsync("pre-table", false, CancellationToken.None);

        Assert.True(result.IsSuccess);
        await using var read = database.CreateContext();
        Assert.Empty(await read.Set<UserSession>().ToListAsync());
        Assert.All(await read.RefreshTokens.ToListAsync(), t => Assert.Equal(sessionId, t.SessionId));
    }

    [PostgresFact]
    public async Task Schema_RejectsAnAllZeroIdAndANonPositiveLifetime()
    {
        await using var database = await CreateDatabaseAsync();
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        await RejectAsync(Session(Guid.Empty, now, now.AddHours(1)));
        await RejectAsync(Session(Guid.NewGuid(), now, now));

        async Task RejectAsync(UserSession session)
        {
            await using var context = database.CreateContext();
            context.Add(session);
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Equal(PostgresErrorCodes.CheckViolation, Assert.IsType<PostgresException>(ex.InnerException).SqlState);
        }

        UserSession Session(Guid id, DateTime createdAt, DateTime expiresAt) => new()
        {
            Id = id,
            UserId = _userId,
            CreatedAt = createdAt,
            ExpiresAt = expiresAt,
            IsPersistent = false
        };
    }

    private static bool HasAddedSession(DbContext context) =>
        context.ChangeTracker.Entries<UserSession>().Any(e => e.State == EntityState.Added);

    private async Task<IdentityPostgresDatabase> CreateDatabaseAsync()
    {
        var database = await IdentityPostgresDatabase.CreateAsync();
        await using var seed = database.CreateContext();
        seed.Users.Add(new ApplicationUser { Id = _userId, UserName = "member", SecurityStamp = Stamp });
        await seed.SaveChangesAsync();
        return database;
    }

    private Task<ApplicationUser> ReadUserAsync(MyProjectDbContext context) =>
        context.Users.SingleAsync(u => u.Id == _userId);

    private async Task RotateStampAsync(IdentityPostgresDatabase database, bool invalidateTokens)
    {
        await using var other = database.CreateContext();
        if (invalidateTokens)
        {
            await other.RefreshTokens.Where(t => t.UserId == _userId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.IsInvalidated, true));
        }

        await other.Users.Where(u => u.Id == _userId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, "rotated"));
    }

    private static async Task AssertNothingIssuedAsync(IdentityPostgresDatabase database)
    {
        await using var read = database.CreateContext();
        Assert.Empty(await read.Set<UserSession>().ToListAsync());
        Assert.Empty(await read.RefreshTokens.ToListAsync());
    }

    private TokenSessionService CreateSut(MyProjectDbContext context)
    {
        var tokenProvider = Substitute.For<ITokenProvider>();
        tokenProvider.GenerateAccessToken(Arg.Any<ApplicationUser>(), Arg.Any<Guid?>(), Arg.Any<AccessTokenWindow>()).Returns("access");
        tokenProvider.GenerateRefreshToken().Returns(_ => Guid.NewGuid().ToString("N"));

        return new TokenSessionService(tokenProvider, _timeProvider, Substitute.For<ICookieService>(),
            Substitute.For<HybridCache>(), Options.Create(_options), context,
            NullLogger<TokenSessionService>.Instance, new AuthenticationMetrics(_meterFactory));
    }

    /// <summary>Runs a step once, right after the intercepted context's first successful save.</summary>
    private sealed class RunOnceAfterSaveInterceptor(Func<Task> step) : SaveChangesInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (!Ran)
            {
                Ran = true;
                await step();
            }

            return result;
        }
    }
}
