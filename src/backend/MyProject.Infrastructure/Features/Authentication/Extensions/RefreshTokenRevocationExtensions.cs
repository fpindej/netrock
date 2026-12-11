using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Logging;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Infrastructure.Features.Authentication.Extensions;

/// <summary>
/// Bulk refresh token revocation that tolerates concurrent refreshes.
/// </summary>
internal static class RefreshTokenRevocationExtensions
{
    /// <summary>
    /// Number of tracked save attempts before falling back to an unconditional bulk update.
    /// </summary>
    private const int MaxAttempts = 3;

    /// <param name="dbContext">The database context to revoke tokens in.</param>
    extension(MyProjectDbContext dbContext)
    {
        /// <summary>
        /// Marks every non-invalidated refresh token of the user as invalidated.
        /// <para>
        /// Guarantee: tokens are invalidated through tracked updates guarded by the
        /// <see cref="RefreshToken.IsUsed"/>, <see cref="RefreshToken.IsInvalidated"/> and
        /// <see cref="RefreshToken.ReissueCount"/> concurrency tokens. A refresh rotates or reissues only in the same
        /// transaction as an update of its parent token, so it either commits before this method's read (and its new
        /// token is read and invalidated), commits between the read and the save (the parent update here conflicts,
        /// the tracked entries are reloaded and the query re-runs, now including the new token), or runs after the
        /// save (its own guarded update hits an invalidated parent and fails closed).
        /// </para>
        /// <para>
        /// If conflicts persist for <see cref="MaxAttempts"/> attempts, the method logs an error and falls back to an
        /// unconditional bulk <c>UPDATE</c> instead of throwing. Under READ COMMITTED that statement may miss a token
        /// committed while it waited for a row lock, which is why it is only a last resort. Callers must still
        /// rotate the security stamp regardless of the outcome (see <c>TokenSessionService.RevokeUserTokensAsync</c>).
        /// </para>
        /// <para>
        /// Does nothing (and flushes no unrelated pending changes) when the user has no active tokens.
        /// </para>
        /// </summary>
        /// <param name="userId">The user whose refresh tokens should be invalidated.</param>
        /// <param name="logger">Logger for the persistent-conflict fallback.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        public async Task InvalidateUserRefreshTokensAsync(Guid userId, ILogger logger,
            CancellationToken cancellationToken)
        {
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                var tokens = await dbContext.RefreshTokens
                    .Where(rt => rt.UserId == userId && !rt.IsInvalidated)
                    .ToListAsync(cancellationToken);

                if (tokens.Count == 0)
                {
                    return;
                }

                foreach (var token in tokens)
                {
                    token.IsInvalidated = true;
                }

                try
                {
                    await dbContext.SaveChangesAsync(cancellationToken);
                    return;
                }
                catch (DbUpdateConcurrencyException ex)
                {
                    // Reload the conflicting entries, then any token edit still pending (a relational provider
                    // rolled the whole batch back), so the next attempt starts from database state.
                    // A row deleted in the meantime is detached by ReloadAsync.
                    var stale = ex.Entries
                        .Concat(dbContext.ChangeTracker.Entries<RefreshToken>()
                            .Where(e => e.State == EntityState.Modified))
                        .DistinctBy(e => e.Entity)
                        .ToList<EntityEntry>();

                    foreach (var entry in stale)
                    {
                        await entry.ReloadAsync(cancellationToken);
                    }
                }
            }

            logger.LogError(
                "Refresh token revocation for user {UserId} kept conflicting with concurrent refreshes, falling back to a bulk update",
                userId);

            foreach (var entry in dbContext.ChangeTracker.Entries<RefreshToken>().ToList())
            {
                entry.State = EntityState.Detached;
            }

            await dbContext.RefreshTokens
                .Where(rt => rt.UserId == userId && !rt.IsInvalidated)
                .ExecuteUpdateAsync(s => s.SetProperty(rt => rt.IsInvalidated, true), cancellationToken);
        }
    }
}
