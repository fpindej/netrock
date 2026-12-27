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
using MyProject.Shared;
using Npgsql;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// A sign-in saves its <see cref="UserSession"/> atomically with the family's first refresh token, and a failed sign-in
/// must never hand out credentials. Refresh requires the original binding and cannot create it.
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

        var tokens = await CreateSut(context).GenerateTokensAsync(await ReadUserAsync(context), false, rememberMe, null);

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
        Assert.Null(session.VerifiedSignInAt);
    }

    [PostgresFact]
    public async Task Refresh_RotationAndGraceReissue_PreserveTheOriginalSignInAndProofTimes()
    {
        await using var database = await CreateDatabaseAsync();
        await using var setup = database.CreateContext();
        var signedInAt = _timeProvider.GetUtcNow().UtcDateTime;
        var verifiedAt = signedInAt.AddSeconds(-5);
        var signIn = await CreateSut(setup).GenerateTokensAsync(await ReadUserAsync(setup), false, true,
            new DateTimeOffset(verifiedAt));
        Assert.NotNull(signIn);
        var original = await setup.Set<UserSession>().SingleAsync();

        _timeProvider.Advance(TimeSpan.FromHours(1));
        var refreshedAt = _timeProvider.GetUtcNow().UtcDateTime;
        // Two tabs use the same parent within the grace window.
        for (var tab = 0; tab < 2; tab++)
        {
            await using var request = database.CreateContext();
            var result = await CreateSut(request).RefreshTokenAsync(signIn.RefreshToken, false, CancellationToken.None);
            Assert.True(result.IsSuccess);
        }

        await using var read = database.CreateContext();
        var session = await read.Set<UserSession>().SingleAsync();
        Assert.Equal(original.Id, session.Id);
        Assert.Equal(signedInAt, session.CreatedAt);
        // Neither a rotation nor a parallel-tab sibling refreshes the proof.
        Assert.Equal(verifiedAt, session.VerifiedSignInAt);
        var family = await read.RefreshTokens.ToListAsync();
        Assert.Equal(1, family.Single(t => t.IsUsed).ReissueCount);
        var successors = family.Where(t => !t.IsUsed).ToList();
        Assert.Equal(2, successors.Count);
        Assert.All(successors, token =>
        {
            Assert.Equal(session.Id, token.SessionId);
            Assert.Equal(refreshedAt, token.CreatedAt);
        });
    }

    [PostgresFact]
    public async Task DeletingTheUser_CascadesToTheSession()
    {
        await using var database = await CreateDatabaseAsync();
        await using (var context = database.CreateContext())
        {
            Assert.NotNull(await CreateSut(context).GenerateTokensAsync(await ReadUserAsync(context), false, false, null));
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

        var tokens = await CreateSut(context).GenerateTokensAsync(await ReadUserAsync(context), false, false, null);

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

        var tokens = await CreateSut(context).GenerateTokensAsync(await ReadUserAsync(context), false, false, null);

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

        var tokens = await CreateSut(context).GenerateTokensAsync(await ReadUserAsync(context), false, false, null);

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

        var tokens = await CreateSut(context).GenerateTokensAsync(await ReadUserAsync(context), false, false, null);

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

        var issued = await CreateSut(context).GenerateTokensAsync(user, false, false, null);

        Assert.True(interceptor.Fired);
        Assert.NotNull(issued);
        await using var verify = database.CreateContext();
        var token = await verify.RefreshTokens.SingleAsync();
        Assert.Equal(HashHelper.Sha256(issued.RefreshToken), token.Token);
        Assert.Equal(token.SessionId, (await verify.Set<UserSession>().SingleAsync()).Id);
    }

    [PostgresFact]
    public async Task GenerateTokens_SlowIssuance_StoresTheProofFlooredToMicrosecondsAndOlderThanTheSession()
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = database.CreateContext();
        // Sub-microsecond ticks that PostgreSQL cannot store.
        var verifiedAt = _timeProvider.GetUtcNow().AddTicks(1_234_567);
        _timeProvider.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromTicks(7));

        Assert.NotNull(await CreateSut(context).GenerateTokensAsync(await ReadUserAsync(context), false, false,
            verifiedAt));

        await using var read = database.CreateContext();
        var session = await read.Set<UserSession>().SingleAsync();
        Assert.Equal(FloorToMicroseconds(verifiedAt.UtcDateTime), session.VerifiedSignInAt);
        Assert.True(session.VerifiedSignInAt < session.CreatedAt);
        // The issuing context holds exactly the stored proof, not a finer value the driver dropped.
        Assert.Equal(session.VerifiedSignInAt,
            context.ChangeTracker.Entries<UserSession>().Single().Entity.VerifiedSignInAt);
    }

    [PostgresFact]
    public async Task GenerateTokens_ProofLaterThanIssuance_IsCappedAtTheSessionCreation()
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = database.CreateContext();
        _timeProvider.Advance(TimeSpan.FromTicks(7));
        var createdAt = _timeProvider.GetUtcNow();

        Assert.NotNull(await CreateSut(context).GenerateTokensAsync(await ReadUserAsync(context), false, false,
            createdAt.AddMinutes(1)));

        await using var read = database.CreateContext();
        var session = await read.Set<UserSession>().SingleAsync();
        Assert.Equal(FloorToMicroseconds(createdAt.UtcDateTime), session.VerifiedSignInAt);
        Assert.True(session.VerifiedSignInAt <= session.CreatedAt);
    }

    [PostgresFact]
    public async Task GenerateTokens_CommitAcknowledgementLostWithSubMicrosecondProof_ReturnsTheCommittedPair()
    {
        await using var database = await CreateDatabaseAsync();
        var verifiedAt = _timeProvider.GetUtcNow().AddTicks(-3);
        _timeProvider.Advance(TimeSpan.FromTicks(1_234_567));
        var interceptor = new FailFirstCommitAfterSuccessInterceptor();
        await using var context = database.CreateContext(interceptor);

        var issued = await CreateSut(context).GenerateTokensAsync(await ReadUserAsync(context), false, false,
            verifiedAt);

        Assert.True(interceptor.Fired);
        Assert.NotNull(issued);
        await using var verify = database.CreateContext();
        Assert.Equal(HashHelper.Sha256(issued.RefreshToken), (await verify.RefreshTokens.SingleAsync()).Token);
        Assert.Equal(FloorToMicroseconds(verifiedAt.UtcDateTime),
            (await verify.Set<UserSession>().SingleAsync()).VerifiedSignInAt);
    }

    [PostgresTheory]
    [InlineData("none")]
    [InlineData("older")]
    [InlineData("newer")]
    [InlineData("unexpected")]
    public async Task GenerateTokens_ReplayFindsThePairWithOtherProof_DoesNotReturnCredentials(string committed)
    {
        await using var database = await CreateDatabaseAsync();
        var verifiedAt = _timeProvider.GetUtcNow().AddSeconds(-30);
        var interceptor = new FailFirstCommitAfterSuccessInterceptor(async () =>
        {
            // One microsecond is the smallest difference PostgreSQL keeps.
            DateTime? other = committed switch
            {
                "none" => null,
                "older" => verifiedAt.UtcDateTime.AddTicks(-TimeSpan.TicksPerMicrosecond),
                "newer" => verifiedAt.UtcDateTime.AddTicks(TimeSpan.TicksPerMicrosecond),
                _ => verifiedAt.UtcDateTime
            };
            await using var writer = database.CreateContext();
            await writer.Set<UserSession>().ExecuteUpdateAsync(s => s.SetProperty(x => x.VerifiedSignInAt, other));
        });
        await using var context = database.CreateContext(interceptor);
        var user = await ReadUserAsync(context);

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            CreateSut(context).GenerateTokensAsync(user, false, false, committed == "unexpected" ? null : verifiedAt));

        Assert.True(interceptor.Fired);
        Assert.False(context.ChangeTracker.HasChanges());
    }

    [PostgresFact]
    public async Task GenerateTokens_RevokedBetweenCommitAndReplay_RejectsWithoutReturningCredentials()
    {
        await using var database = await CreateDatabaseAsync();
        var interceptor = new FailFirstCommitAfterSuccessInterceptor(() => RotateStampAsync(database, invalidateTokens: true));
        await using var context = database.CreateContext(interceptor);

        var issued = await CreateSut(context).GenerateTokensAsync(await ReadUserAsync(context), false, false, null);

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

        var issued = await CreateSut(context).GenerateTokensAsync(await ReadUserAsync(context), false, false, null);

        Assert.True(interceptor.Ran);
        Assert.Null(issued);
        await AssertNothingIssuedAsync(database);
    }

    [PostgresFact]
    public async Task Issue_ForAnotherAccountOrChallengeWithProof_RejectsBeforeTrackingAnyRows()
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
        // A challenge proves nothing yet, so it never carries proof.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            context.TrySaveIssuedAsync(user, new TwoFactorChallenge { UserId = user.Id }, now, now));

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
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Refresh_FamilyWithoutSessionRecord_DeniedWithoutWritingSessions(bool legacyNullSessionId, bool replay)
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
                IsUsed = replay,
                UsedAt = replay ? _timeProvider.GetUtcNow().UtcDateTime.AddMinutes(-5) : null,
                CreatedAt = _timeProvider.GetUtcNow().UtcDateTime.AddHours(-1),
                ExpiredAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(1)
            });
            await seed.SaveChangesAsync();
        }

        await using var context = database.CreateContext();
        var result = await CreateSut(context).RefreshTokenAsync("pre-table", false, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenInvalidated, result.Error);
        await using var read = database.CreateContext();
        Assert.Empty(await read.Set<UserSession>().ToListAsync());
        var parent = await read.RefreshTokens.SingleAsync();
        Assert.Equal(replay, parent.IsUsed);
        Assert.False(parent.IsInvalidated);
        Assert.Equal(Stamp, (await ReadUserAsync(read)).SecurityStamp);
        Assert.Equal(sessionId, parent.SessionId);
    }

    [PostgresTheory]
    [InlineData("account", false)]
    [InlineData("revoked", false)]
    [InlineData("expiry", false)]
    [InlineData("persistence", false)]
    [InlineData("account", true)]
    [InlineData("revoked", true)]
    [InlineData("expiry", true)]
    [InlineData("persistence", true)]
    public async Task Refresh_BrokenBinding_DeniesWithoutIssuingOrRevokingOtherSessions(string change, bool replay)
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = database.CreateContext();
        var user = await ReadUserAsync(context);
        var sut = CreateSut(context);
        var first = await sut.GenerateTokensAsync(user, false, false, null);
        Assert.NotNull(first);
        var sessionId = (await context.Set<UserSession>().SingleAsync()).Id;
        Assert.NotNull(await sut.GenerateTokensAsync(user, false, false, null));

        // Keep the original account, token and session tracked in the service's context.
        await using var writer = database.CreateContext();
        var session = writer.Set<UserSession>().Where(s => s.Id == sessionId);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        switch (change)
        {
            case "account":
                var other = new ApplicationUser { Id = Guid.NewGuid(), UserName = "other", SecurityStamp = Stamp };
                writer.Users.Add(other);
                await writer.SaveChangesAsync();
                await session.ExecuteUpdateAsync(s => s.SetProperty(x => x.UserId, other.Id));
                break;
            case "revoked":
                await session.ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now));
                break;
            case "expiry":
                await session.ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAt, x => x.ExpiresAt.AddSeconds(-1)));
                break;
            case "persistence":
                await session.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsPersistent, true));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change));
        }

        if (replay)
        {
            await writer.RefreshTokens.Where(t => t.SessionId == sessionId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.IsUsed, true).SetProperty(t => t.UsedAt, now));
            _timeProvider.Advance(TimeSpan.FromMinutes(1));
            context.ChangeTracker.Clear();
        }

        var result = await sut.RefreshTokenAsync(first.RefreshToken, false, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenInvalidated, result.Error);
        await using var verify = database.CreateContext();
        var tokens = await verify.RefreshTokens.ToListAsync();
        Assert.Equal(2, tokens.Count);
        Assert.All(tokens, t => Assert.False(t.IsInvalidated));
        Assert.Equal(replay, tokens.Single(t => t.SessionId == sessionId).IsUsed);
        Assert.Null((await verify.Set<UserSession>().SingleAsync(s => s.Id != sessionId)).RevokedAt);
        Assert.Equal(Stamp, (await ReadUserAsync(verify)).SecurityStamp);
    }

    [PostgresTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Refresh_RevokedSessionDuringClaim_RollsBackEvenWithoutTokenConflict(bool sibling, bool conflict)
    {
        await using var database = await CreateDatabaseAsync();
        await using var setup = database.CreateContext();
        var signIn = await CreateSut(setup).GenerateTokensAsync(await ReadUserAsync(setup), false, false, null);
        Assert.NotNull(signIn);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        if (sibling)
        {
            await setup.RefreshTokens.ExecuteUpdateAsync(s =>
                s.SetProperty(t => t.IsUsed, true).SetProperty(t => t.UsedAt, now));
        }

        var race = new RunOnceBeforeSaveInterceptor(
            db => db.ChangeTracker.Entries<RefreshToken>().Any(t => t.State == EntityState.Modified),
            async () =>
            {
                await using var other = database.CreateContext();
                if (conflict)
                {
                    await other.RefreshTokens.ExecuteUpdateAsync(s => s.SetProperty(t => t.IsUsed, true)
                        .SetProperty(t => t.UsedAt, now).SetProperty(t => t.ReissueCount, sibling ? 1 : 0));
                }

                await other.Set<UserSession>().ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now));
            });
        await using var context = database.CreateContext(race);
        var result = await CreateSut(context).RefreshTokenAsync(signIn.RefreshToken, false, CancellationToken.None);

        Assert.True(race.Ran);
        Assert.Equal(ErrorMessages.Auth.TokenInvalidated, result.Error);
        await using var read = database.CreateContext();
        var parent = await read.RefreshTokens.SingleAsync();
        Assert.Equal(sibling || conflict, parent.IsUsed);
        Assert.Equal(sibling && conflict ? 1 : 0, parent.ReissueCount);
    }

    [PostgresFact]
    public async Task Refresh_ClaimedDuringSlowLookup_IsConcurrentEvenWhenTheReadFinishesAfterGrace()
    {
        await using var database = await CreateDatabaseAsync();
        await using var setup = database.CreateContext();
        var signIn = await CreateSut(setup).GenerateTokensAsync(await ReadUserAsync(setup), false, false, null);
        Assert.NotNull(signIn);
        var hold = new HeldCommand("FROM auth.\"RefreshTokens\"");
        await using var slow = database.CreateContext(hold);
        var pending = CreateSut(slow).RefreshTokenAsync(signIn.RefreshToken, false, CancellationToken.None);
        try
        {
            await hold.Reached.WaitAsync(TimeSpan.FromSeconds(30));
            _timeProvider.Advance(TimeSpan.FromSeconds(1));
            await using var winner = database.CreateContext();
            var rotated = await CreateSut(winner).RefreshTokenAsync(signIn.RefreshToken, false, CancellationToken.None);
            Assert.True(rotated.IsSuccess);
            _timeProvider.Advance(_options.Jwt.RefreshToken.ReuseGracePeriod + TimeSpan.FromSeconds(1));
        }
        finally
        {
            hold.Release();
            await pending.WaitAsync(TimeSpan.FromSeconds(30));
        }

        Assert.True((await pending).IsSuccess);
        await using var read = database.CreateContext();
        Assert.Equal(1, (await read.RefreshTokens.SingleAsync(t => t.IsUsed)).ReissueCount);
        Assert.Equal(Stamp, (await ReadUserAsync(read)).SecurityStamp);
    }

    [PostgresTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Refresh_DelayedLoser_UsesOriginalPresentationForGraceAndCurrentTimeForExpiry(
        bool sibling, bool expiresDuringWait)
    {
        await using var database = await CreateDatabaseAsync();
        await using var setup = database.CreateContext();
        var signIn = await CreateSut(setup).GenerateTokensAsync(await ReadUserAsync(setup), false, false, null);
        Assert.NotNull(signIn);
        var parent = await setup.RefreshTokens.SingleAsync();
        if (expiresDuringWait)
        {
            _timeProvider.Advance(parent.ExpiredAt - _timeProvider.GetUtcNow().UtcDateTime - TimeSpan.FromSeconds(2));
        }

        var presentedAt = _timeProvider.GetUtcNow();
        if (sibling)
        {
            var first = await CreateSut(setup).RefreshTokenAsync(signIn.RefreshToken, false, CancellationToken.None);
            Assert.True(first.IsSuccess);
        }

        var race = new RunOnceBeforeSaveInterceptor(_ => true, async () =>
        {
            await using var winner = database.CreateContext();
            var rotated = await CreateSut(winner).RefreshTokenAsync(signIn.RefreshToken, false, CancellationToken.None);
            Assert.True(rotated.IsSuccess);
            _timeProvider.Advance(_options.Jwt.RefreshToken.ReuseGracePeriod + TimeSpan.FromSeconds(3));
        });
        await using var loser = database.CreateContext(race);
        var result = await CreateSut(loser).RefreshTokenAsync(signIn.RefreshToken, false, CancellationToken.None);

        Assert.True(race.Ran);
        await using var read = database.CreateContext();
        var family = await read.RefreshTokens.ToListAsync();
        var claimed = family.Single(t => t.Id == parent.Id);
        Assert.Equal(presentedAt.UtcDateTime, claimed.UsedAt);
        Assert.Equal(Stamp, (await ReadUserAsync(read)).SecurityStamp);
        Assert.Null((await read.Set<UserSession>().SingleAsync()).RevokedAt);
        Assert.All(family, t => Assert.False(t.IsInvalidated));
        var competingReissues = sibling ? 1 : 0;
        if (expiresDuringWait)
        {
            Assert.Equal(ErrorMessages.Auth.TokenExpired, result.Error);
            Assert.Equal(competingReissues, claimed.ReissueCount);
            Assert.Equal(2 + competingReissues, family.Count);
        }
        else
        {
            Assert.True(result.IsSuccess);
            Assert.Equal(competingReissues + 1, claimed.ReissueCount);
            Assert.Equal(3 + competingReissues, family.Count);
            var child = family.Single(t => t.Token == HashHelper.Sha256(result.Value.RefreshToken));
            Assert.Equal(_timeProvider.GetUtcNow().UtcDateTime, child.CreatedAt);
            Assert.Equal(parent.ExpiredAt, child.ExpiredAt);
        }
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refresh_DeadlineDuringClaim_RollsBackWithoutTreatingDelayAsTheft(bool sibling)
    {
        await using var database = await CreateDatabaseAsync();
        await using var setup = database.CreateContext();
        var user = await ReadUserAsync(setup);
        var signIn = await CreateSut(setup).GenerateTokensAsync(user, false, false, null);
        Assert.NotNull(signIn);
        var deadline = (await setup.RefreshTokens.SingleAsync()).ExpiredAt;
        _timeProvider.Advance(deadline - _timeProvider.GetUtcNow().UtcDateTime - TimeSpan.FromSeconds(2));
        if (sibling)
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            await setup.RefreshTokens.ExecuteUpdateAsync(s =>
                s.SetProperty(t => t.IsUsed, true).SetProperty(t => t.UsedAt, now));
        }

        Assert.NotNull(await CreateSut(setup).GenerateTokensAsync(user, false, false, null));
        var delay = new RunOnceBeforeSaveInterceptor(_ => true, () =>
        {
            _timeProvider.Advance(_options.Jwt.RefreshToken.ReuseGracePeriod + TimeSpan.FromSeconds(3));
            return Task.CompletedTask;
        });
        await using var request = database.CreateContext(delay);
        var result = await CreateSut(request).RefreshTokenAsync(signIn.RefreshToken, false, CancellationToken.None);

        Assert.True(delay.Ran);
        Assert.Equal(ErrorMessages.Auth.TokenExpired, result.Error);
        Assert.False(request.ChangeTracker.HasChanges());
        await using var read = database.CreateContext();
        var tokens = await read.RefreshTokens.ToListAsync();
        Assert.Equal(2, tokens.Count);
        Assert.Equal(sibling, tokens.Single(t => t.ExpiredAt == deadline).IsUsed);
        Assert.All(tokens, t => Assert.Equal(0, t.ReissueCount));
        Assert.False(await read.Set<UserSession>().AnyAsync(s => s.RevokedAt != null));
        Assert.Equal(Stamp, (await ReadUserAsync(read)).SecurityStamp);
    }

    [PostgresFact]
    public async Task Refresh_HoldsSessionLockUntilCommit_ThenRevocationBlocksTheSuccessor()
    {
        await using var database = await CreateDatabaseAsync();
        await using var setup = database.CreateContext();
        var signIn = await CreateSut(setup).GenerateTokensAsync(await ReadUserAsync(setup), false, false, null);
        Assert.NotNull(signIn);
        var hold = new HeldCommit();
        await using var request = database.CreateContext(hold);
        await using var writer = database.CreateContext();
        var refresh = CreateSut(request).RefreshTokenAsync(signIn.RefreshToken, false, CancellationToken.None);
        await hold.Reached.WaitAsync(TimeSpan.FromSeconds(30));
        var revoke = writer.RevokeUserSessionRecordsAsync(_userId, _timeProvider.GetUtcNow().UtcDateTime);
        try
        {
            await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
            Assert.False(revoke.IsCompleted);
        }
        finally
        {
            hold.Release();
            await Task.WhenAll(refresh, revoke).WaitAsync(TimeSpan.FromSeconds(30));
        }

        var issued = await refresh;
        Assert.True(issued.IsSuccess);
        await using var next = database.CreateContext();
        var denied = await CreateSut(next).RefreshTokenAsync(issued.Value.RefreshToken, false, CancellationToken.None);
        Assert.Equal(ErrorMessages.Auth.TokenInvalidated, denied.Error);
        Assert.Equal(2, await next.RefreshTokens.CountAsync());
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refresh_LostCommitResponse_ReturnsTheCommittedSuccessorOnce(bool sibling)
    {
        await using var database = await CreateDatabaseAsync();
        await using var setup = database.CreateContext();
        var signIn = await CreateSut(setup).GenerateTokensAsync(await ReadUserAsync(setup), false, false, null);
        Assert.NotNull(signIn);
        if (sibling)
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            await setup.RefreshTokens.ExecuteUpdateAsync(s =>
                s.SetProperty(t => t.IsUsed, true).SetProperty(t => t.UsedAt, now));
        }

        var drop = new FailFirstCommitAfterSuccessInterceptor();
        await using var request = database.CreateContext(drop);
        var result = await CreateSut(request).RefreshTokenAsync(signIn.RefreshToken, false, CancellationToken.None);

        Assert.True(drop.Fired);
        Assert.True(result.IsSuccess);
        Assert.False(request.ChangeTracker.HasChanges());
        await using var read = database.CreateContext();
        var family = await read.RefreshTokens.ToListAsync();
        Assert.Equal(2, family.Count);
        Assert.Equal(sibling ? 1 : 0, family.Single(t => t.IsUsed).ReissueCount);
        Assert.Equal(HashHelper.Sha256(result.Value.RefreshToken), family.Single(t => !t.IsUsed).Token);
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refresh_RevokedDuringCommitInterruption_DeniesWithoutExtraSuccessor(bool committed)
    {
        await using var database = await CreateDatabaseAsync();
        await using var setup = database.CreateContext();
        var signIn = await CreateSut(setup).GenerateTokensAsync(await ReadUserAsync(setup), false, false, null);
        Assert.NotNull(signIn);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        async Task RevokeAsync()
        {
            await using var other = database.CreateContext();
            await other.Set<UserSession>().ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now));
        }

        IInterceptor interruption = committed
            ? new FailFirstCommitAfterSuccessInterceptor(RevokeAsync)
            : new RollbackBeforeCommitInterceptor(RevokeAsync);
        await using var request = database.CreateContext(interruption);
        var result = await CreateSut(request).RefreshTokenAsync(signIn.RefreshToken, false, CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.TokenInvalidated, result.Error);
        await using var read = database.CreateContext();
        Assert.Equal(now, (await read.Set<UserSession>().SingleAsync()).RevokedAt);
        var family = await read.RefreshTokens.ToListAsync();
        Assert.Equal(committed ? 2 : 1, family.Count);
        Assert.All(family, t => Assert.Equal(0, t.ReissueCount));
    }

    [PostgresFact]
    public async Task Schema_RejectsAnAllZeroIdANonPositiveLifetimeAndProofAfterCreation()
    {
        await using var database = await CreateDatabaseAsync();
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        await RejectAsync(Session(Guid.Empty, now, now.AddHours(1)));
        await RejectAsync(Session(Guid.NewGuid(), now, now));
        await RejectAsync(Session(Guid.NewGuid(), now, now.AddHours(1), verifiedSignInAt: now.AddTicks(10)));

        async Task RejectAsync(UserSession session)
        {
            await using var context = database.CreateContext();
            context.Add(session);
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Equal(PostgresErrorCodes.CheckViolation, Assert.IsType<PostgresException>(ex.InnerException).SqlState);
        }

        UserSession Session(Guid id, DateTime createdAt, DateTime expiresAt, DateTime? verifiedSignInAt = null) => new()
        {
            Id = id,
            UserId = _userId,
            CreatedAt = createdAt,
            ExpiresAt = expiresAt,
            IsPersistent = false,
            VerifiedSignInAt = verifiedSignInAt
        };
    }

    private static DateTime FloorToMicroseconds(DateTime value) =>
        new(value.Ticks - value.Ticks % TimeSpan.TicksPerMicrosecond, DateTimeKind.Utc);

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
        tokenProvider.GenerateAccessToken(Arg.Any<ApplicationUser>(), Arg.Any<Guid>(), Arg.Any<AccessTokenWindow>()).Returns("access");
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
