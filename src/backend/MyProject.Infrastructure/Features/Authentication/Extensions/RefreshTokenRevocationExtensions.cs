using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using MyProject.Application.Caching.Constants;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Infrastructure.Features.Authentication.Extensions;

/// <summary>
/// Session revocation (refresh token invalidation plus security stamp rotation) that tolerates concurrent
/// refreshes and cannot be cancelled by a client disconnect.
/// </summary>
internal static class RefreshTokenRevocationExtensions
{
    /// <summary>
    /// Number of tracked save attempts before falling back to an unconditional bulk update.
    /// </summary>
    private const int MaxAttempts = 3;

    /// <summary>
    /// Maximum number of bulk update passes in the fallback before giving up and logging an error.
    /// </summary>
    private const int MaxBulkPasses = 5;

    /// <summary>
    /// Maximum number of security stamp save attempts before the rotation is reported as failed.
    /// </summary>
    private const int MaxStampAttempts = 3;

    /// <param name="dbContext">The database context the revocation runs in (shared with Identity).</param>
    extension(MyProjectDbContext dbContext)
    {
        /// <summary>
        /// Revokes every session of a user: invalidates all refresh tokens and open two-factor challenges, then
        /// rotates the security stamp (invalidating all access tokens) and evicts the cached stamp.
        /// <para>
        /// A sign-in that read the user before the rotation cannot outlive this. If the rotation came first,
        /// <see cref="SignInIssuanceExtensions"/> rejects it. If its token was saved first, the invalidation that
        /// follows the rotation finds it. That token may already have been refreshed into an access token with the new
        /// stamp, so the stamp is then rotated once more.
        /// </para>
        /// <para>
        /// Fails safe: every step runs in a <c>finally</c> block, so a failure in one never skips the next. Pending
        /// refresh token edits are detached first, so they cannot poison the stamp save on the shared context, and the
        /// cache eviction runs even if the rotation fails. Nothing here observes a cancellation token, and
        /// <see cref="UserManager{TUser}"/> is deliberately not used (it returns a failed save as a result instead of
        /// retrying, and a project that registers <c>AspNetUserManager</c> would make it cancel on
        /// <c>RequestAborted</c>), so a client disconnect cannot abort logout, password change, or theft revocation.
        /// </para>
        /// </summary>
        /// <param name="userId">The user whose sessions should be revoked.</param>
        /// <param name="hybridCache">Cache holding the security stamp used by JWT validation.</param>
        /// <param name="logger">Logger for fallback and failure paths.</param>
        /// <exception cref="InvalidOperationException">The security stamp could not be rotated.</exception>
        public async Task RevokeUserSessionsAsync(Guid userId, HybridCache hybridCache, ILogger logger)
        {
            try
            {
                await dbContext.InvalidateIssuedAsync(userId, logger);
            }
            finally
            {
                try
                {
                    await dbContext.RotateSecurityStampAsync(userId, hybridCache, logger);
                }
                finally
                {
                    var rotateAgain = true;
                    try
                    {
                        rotateAgain = await dbContext.InvalidateIssuedAsync(userId, logger);
                    }
                    finally
                    {
                        if (rotateAgain)
                        {
                            await dbContext.RotateSecurityStampAsync(userId, hybridCache, logger);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Invalidates the user's refresh tokens and closes their open two-factor challenges, the second even if the
        /// first fails.
        /// </summary>
        /// <returns><c>true</c> if there were active refresh tokens.</returns>
        private async Task<bool> InvalidateIssuedAsync(Guid userId, ILogger logger)
        {
            try
            {
                return await dbContext.InvalidateUserRefreshTokensAsync(userId, logger);
            }
            catch (Exception ex)
            {
                // Log here: if a later step throws too, its exception replaces this one.
                logger.LogError(ex, "Refresh token invalidation failed for user {TargetUserId} during session revocation",
                    userId);
                throw;
            }
            finally
            {
                dbContext.DetachPendingRefreshTokenEdits();
                await dbContext.InvalidateTwoFactorChallengesAsync(userId);
            }
        }

        /// <summary>
        /// Marks every open two-factor challenge of the user as used, so a sign-in that is waiting for its code must
        /// start again. Not cancellable.
        /// </summary>
        private async Task InvalidateTwoFactorChallengesAsync(Guid userId)
        {
            var open = dbContext.TwoFactorChallenges.Where(challenge => challenge.UserId == userId && !challenge.IsUsed);

            // Unconditional, so attempts that keep changing a challenge cannot hold off the revocation
            if (dbContext.Database.IsRelational())
            {
                await open.ExecuteUpdateAsync(
                    setters => setters.SetProperty(challenge => challenge.IsUsed, true), CancellationToken.None);
                return;
            }

            // The InMemory test provider has no bulk updates
            foreach (var challenge in await open.ToListAsync(CancellationToken.None))
            {
                challenge.IsUsed = true;
            }

            await dbContext.SaveChangesAsync(CancellationToken.None);
        }

        /// <summary>
        /// Marks every non-invalidated refresh token of the user as invalidated. Not cancellable.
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
        /// If conflicts persist for <see cref="MaxAttempts"/> attempts, the method logs an error and falls back to
        /// unconditional bulk <c>UPDATE</c>s. Under READ COMMITTED a single bulk statement can miss a token committed
        /// while it waited for a row lock, so the update is repeated until it affects no rows (at most
        /// <see cref="MaxBulkPasses"/> passes; hitting the cap is logged as an error).
        /// </para>
        /// <para>
        /// On any exception, pending refresh token edits are detached before rethrowing so they cannot leak into a
        /// later save on the shared context. Does nothing (and flushes no unrelated pending changes) when the user
        /// has no active tokens.
        /// </para>
        /// </summary>
        /// <param name="userId">The user whose refresh tokens should be invalidated.</param>
        /// <param name="logger">Logger for the persistent-conflict fallback.</param>
        /// <returns><c>true</c> if there were active tokens to invalidate.</returns>
        public async Task<bool> InvalidateUserRefreshTokensAsync(Guid userId, ILogger logger)
        {
            try
            {
                if (await dbContext.TryInvalidateTrackedAsync(userId) is { } hadActiveTokens)
                {
                    return hadActiveTokens;
                }

                logger.LogError(
                    "Refresh token revocation for user {TargetUserId} kept conflicting with concurrent refreshes, falling back to a bulk update",
                    userId);

                await dbContext.InvalidateInBulkAsync(userId, logger);
                return true;
            }
            catch
            {
                dbContext.DetachPendingRefreshTokenEdits();
                throw;
            }
        }

        /// <summary>
        /// Detaches every tracked <see cref="RefreshToken"/> entry that is not <see cref="EntityState.Unchanged"/>,
        /// so a stale pending edit cannot be flushed (and fail) by an unrelated save on the shared context.
        /// </summary>
        private void DetachPendingRefreshTokenEdits()
        {
            foreach (var entry in dbContext.ChangeTracker.Entries<RefreshToken>()
                         .Where(e => e.State != EntityState.Unchanged)
                         .ToList())
            {
                entry.State = EntityState.Detached;
            }
        }

        /// <summary>
        /// Invalidates the user's tokens through guarded tracked updates, retrying on concurrency conflicts.
        /// </summary>
        /// <returns>
        /// Whether there were active tokens, or <c>null</c> when conflicts persisted for every attempt.
        /// </returns>
        private async Task<bool?> TryInvalidateTrackedAsync(Guid userId)
        {
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                var tokens = await dbContext.RefreshTokens
                    .Where(rt => rt.UserId == userId && !rt.IsInvalidated)
                    .ToListAsync(CancellationToken.None);

                if (tokens.Count == 0)
                {
                    return attempt > 1;
                }

                foreach (var token in tokens)
                {
                    token.IsInvalidated = true;
                }

                try
                {
                    await dbContext.SaveChangesAsync(CancellationToken.None);
                    return true;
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
                        await entry.ReloadAsync(CancellationToken.None);
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// Last-resort unconditional bulk invalidation, repeated until a pass affects no rows.
        /// </summary>
        private async Task InvalidateInBulkAsync(Guid userId, ILogger logger)
        {
            foreach (var entry in dbContext.ChangeTracker.Entries<RefreshToken>().ToList())
            {
                entry.State = EntityState.Detached;
            }

            for (var pass = 1; pass <= MaxBulkPasses; pass++)
            {
                var affected = await dbContext.RefreshTokens
                    .Where(rt => rt.UserId == userId && !rt.IsInvalidated)
                    .ExecuteUpdateAsync(s => s.SetProperty(rt => rt.IsInvalidated, true), CancellationToken.None);

                if (affected == 0)
                {
                    return;
                }
            }

            logger.LogError(
                "Bulk refresh token revocation for user {TargetUserId} still found active tokens after the maximum number of passes",
                userId);
        }

        /// <summary>
        /// Rotates the user's security stamp directly through the shared context, mirroring Identity's
        /// <c>UserManager.UpdateSecurityStampAsync</c> for this field: a new random stamp (Base32 of 20 random bytes,
        /// the same format as Identity's <c>NewSecurityStamp</c>) plus a new <c>ConcurrencyStamp</c>. JWT validation
        /// only compares SHA-256 hashes of the stamp, so any fresh value invalidates every issued access token.
        /// Retries on <see cref="DbUpdateConcurrencyException"/> with the reloaded user. The cached stamp is evicted in
        /// a <c>finally</c> block, even if rotation fails. Does nothing if the user no longer exists (their tokens are
        /// cascade-deleted and stamp validation fails closed for a missing user). Not cancellable. On its own it
        /// leaves refresh tokens valid, so a role change makes the user silently re-authenticate.
        /// </summary>
        /// <param name="userId">The user whose stamp should be rotated.</param>
        /// <param name="hybridCache">Cache holding the security stamp used by JWT validation.</param>
        /// <param name="logger">Logger for the failure path.</param>
        /// <exception cref="InvalidOperationException">The stamp could not be rotated after all attempts.</exception>
        public async Task RotateSecurityStampAsync(Guid userId, HybridCache hybridCache, ILogger logger)
        {
            try
            {
                // FindAsync returns the tracked instance when the caller already loaded the user on this context.
                var user = await dbContext.Users.FindAsync([userId], CancellationToken.None);

                for (var attempt = 1; attempt <= MaxStampAttempts; attempt++)
                {
                    if (user is null)
                    {
                        return;
                    }

                    user.SecurityStamp = SecurityStampRotationExtensions.NewSecurityStamp();
                    user.ConcurrencyStamp = Guid.NewGuid().ToString();

                    try
                    {
                        // Flushes every pending change on the shared context, not just the stamp. That is
                        // intentional: it completes work a disconnect cancelled earlier in the request (an audit
                        // event AuditService left Added on cancellation, an authenticator reset). It is also why
                        // AuditService detaches an audit event whose own save failed, so a persistently failing
                        // insert cannot make this save fail open.
                        await dbContext.SaveChangesAsync(CancellationToken.None);
                        return;
                    }
                    catch (DbUpdateConcurrencyException ex)
                    {
                        foreach (var entry in ex.Entries)
                        {
                            await entry.ReloadAsync(CancellationToken.None);
                        }

                        var userEntry = dbContext.Entry(user);
                        if (userEntry.State == EntityState.Modified)
                        {
                            await userEntry.ReloadAsync(CancellationToken.None);
                        }

                        user = userEntry.State == EntityState.Detached ? null : user;
                    }
                }

                logger.LogError("Security stamp rotation failed for user {TargetUserId}", userId);
                throw new InvalidOperationException("Security stamp rotation failed.");
            }
            finally
            {
                await hybridCache.RemoveAsync(CacheKeys.SecurityStamp(userId), CancellationToken.None);
            }
        }
    }
}
