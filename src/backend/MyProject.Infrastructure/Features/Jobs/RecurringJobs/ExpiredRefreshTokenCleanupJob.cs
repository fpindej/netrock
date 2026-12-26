using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Infrastructure.Features.Jobs.RecurringJobs;

/// <summary>
/// Removes expired and consumed refresh tokens and expired sessions.
/// Runs hourly to keep the RefreshTokens table lean and prevent unbounded growth.
/// </summary>
internal sealed class ExpiredRefreshTokenCleanupJob(
    MyProjectDbContext dbContext,
    TimeProvider timeProvider,
    ILogger<ExpiredRefreshTokenCleanupJob> logger) : IRecurringJobDefinition
{
    /// <inheritdoc />
    public string JobId => "expired-refresh-token-cleanup";

    /// <inheritdoc />
    public string CronExpression => Cron.Hourly();

    /// <summary>
    /// Grace period before deleting expired and used tokens.
    /// For expired tokens it avoids a race condition where a token expires at the exact moment it is
    /// being refreshed: the auth service has loaded the token (still valid) but hasn't called
    /// SaveChangesAsync yet, while the cleanup job deletes the now-expired row, causing a
    /// DbUpdateConcurrencyException.
    /// For used tokens it keeps a just-rotated token around for longer than the refresh token reuse
    /// grace period (at most <see cref="AuthenticationOptions.JwtOptions.RefreshTokenOptions.MaxReuseGracePeriod"/>),
    /// so a concurrent refresh presenting it can still be recognized. Must stay above that maximum;
    /// <c>ExpiredRefreshTokenCleanupJobTests</c> enforces it.
    /// </summary>
    internal static readonly TimeSpan ExpirationGracePeriod = TimeSpan.FromHours(1);

    /// <inheritdoc />
    public async Task ExecuteAsync()
    {
        var cutoff = timeProvider.GetUtcNow().UtcDateTime - ExpirationGracePeriod;

        var deletedCount = await dbContext.RefreshTokens
            .Where(t => t.ExpiredAt < cutoff
                || t.IsInvalidated
                || (t.IsUsed && (t.UsedAt == null || t.UsedAt < cutoff)))
            .ExecuteDeleteAsync();

        // Preserve revoked sessions until the entire family is past its absolute expiry.
        var sessions = await dbContext.Set<UserSession>()
            .Where(s => s.ExpiresAt < cutoff)
            .ExecuteDeleteAsync();

        logger.LogInformation("Deleted {Count} refresh tokens and {SessionCount} expired sessions", deletedCount, sessions);
    }
}
