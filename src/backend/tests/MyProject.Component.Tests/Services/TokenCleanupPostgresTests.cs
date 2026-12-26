using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Jobs.RecurringJobs;

namespace MyProject.Component.Tests.Services;

/// <summary>Exercise bulk cleanup without depending on the in-memory change tracker.</summary>
public class TokenCleanupPostgresTests
{
    [PostgresFact]
    public async Task Cleanup_RetainsGraceBoundaryAndRecentlyRotatedTokensAcrossRepeatedRuns()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var clock = new FakeTimeProvider();
        var now = clock.GetUtcNow().UtcDateTime;
        var cutoff = now.AddHours(-1);
        var owner = Guid.NewGuid();
        context.Users.Add(new ApplicationUser { Id = owner, UserName = "owner" });
        foreach (var (token, expiry, used) in new[]
        {
            ("expired", cutoff.AddSeconds(-1), false),
            ("boundary", cutoff, false),
            ("live", now.AddHours(1), false),
            ("used", now.AddHours(1), true)
        })
        {
            context.Add(new UserSession
            {
                Id = Guid.NewGuid(),
                UserId = owner,
                CreatedAt = now.AddDays(-1),
                ExpiresAt = expiry,
                IsPersistent = false,
                RevokedAt = used ? now : null
            });
            context.EmailTokens.Add(new EmailToken
            {
                UserId = owner,
                Token = token,
                IdentityToken = token,
                CreatedAt = now.AddDays(-1),
                ExpiresAt = expiry,
                IsUsed = used
            });
            context.TwoFactorChallenges.Add(new TwoFactorChallenge
            {
                UserId = owner,
                Token = token,
                CreatedAt = now.AddDays(-1),
                ExpiresAt = expiry,
                IsUsed = used
            });
            context.RefreshTokens.Add(new RefreshToken
            {
                UserId = owner,
                Token = token,
                CreatedAt = now.AddDays(-1),
                ExpiredAt = expiry,
                IsUsed = used,
                UsedAt = used ? now : null
            });
        }
        await context.SaveChangesAsync();

        var refresh = new ExpiredRefreshTokenCleanupJob(context, clock, NullLogger<ExpiredRefreshTokenCleanupJob>.Instance);
        var email = new ExpiredEmailTokenCleanupJob(context, clock, NullLogger<ExpiredEmailTokenCleanupJob>.Instance);
        var challenges = new ExpiredTwoFactorChallengeCleanupJob(context, clock, NullLogger<ExpiredTwoFactorChallengeCleanupJob>.Instance);
        for (var run = 0; run < 2; run++)
        {
            await refresh.ExecuteAsync();
            await email.ExecuteAsync();
            await challenges.ExecuteAsync();
        }

        await using var read = database.CreateContext();
        var sessions = await read.Set<UserSession>().ToListAsync();
        Assert.Equal(3, sessions.Count);
        Assert.All(sessions, session => Assert.True(session.ExpiresAt >= cutoff));
        Assert.Single(sessions, session => session.RevokedAt.HasValue);
        Assert.Equal(["boundary", "live"], await read.EmailTokens.Select(x => x.Token).Order().ToListAsync());
        Assert.Equal(["boundary", "live"], await read.TwoFactorChallenges.Select(x => x.Token).Order().ToListAsync());
        Assert.Equal(["boundary", "live", "used"], await read.RefreshTokens.Select(x => x.Token).Order().ToListAsync());
    }
}
