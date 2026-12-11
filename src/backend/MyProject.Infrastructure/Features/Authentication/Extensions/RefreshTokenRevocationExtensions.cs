using System.Security.Cryptography;
using System.Text;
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
        /// Revokes every session of a user: invalidates all refresh tokens, then rotates the security stamp
        /// (invalidating all access tokens) and evicts the cached stamp.
        /// <para>
        /// Fails safe: the stamp rotation runs in a <c>finally</c> block, after detaching any pending refresh token
        /// edit so it cannot poison the stamp save on the shared context, and the cache eviction runs even if the
        /// rotation fails. Nothing here observes a cancellation token, and <see cref="UserManager{TUser}"/> is
        /// deliberately not used (the web host's <c>AspNetUserManager</c> cancels on <c>RequestAborted</c>), so a
        /// client disconnect cannot abort logout, password change, or theft revocation.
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
                await dbContext.InvalidateUserRefreshTokensAsync(userId, logger);
            }
            catch (Exception ex)
            {
                // Log before the finally: if the stamp rotation throws too, its exception replaces this one.
                logger.LogError(ex, "Refresh token invalidation failed for user {UserId} during session revocation",
                    userId);
                throw;
            }
            finally
            {
                dbContext.DetachPendingRefreshTokenEdits();
                await dbContext.RotateSecurityStampAsync(userId, hybridCache, logger);
            }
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
        public async Task InvalidateUserRefreshTokensAsync(Guid userId, ILogger logger)
        {
            try
            {
                if (await dbContext.TryInvalidateTrackedAsync(userId))
                {
                    return;
                }

                logger.LogError(
                    "Refresh token revocation for user {UserId} kept conflicting with concurrent refreshes, falling back to a bulk update",
                    userId);

                await dbContext.InvalidateInBulkAsync(userId, logger);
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
        /// <returns><c>true</c> when done; <c>false</c> when conflicts persisted for every attempt.</returns>
        private async Task<bool> TryInvalidateTrackedAsync(Guid userId)
        {
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                var tokens = await dbContext.RefreshTokens
                    .Where(rt => rt.UserId == userId && !rt.IsInvalidated)
                    .ToListAsync(CancellationToken.None);

                if (tokens.Count == 0)
                {
                    return true;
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

            return false;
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
                "Bulk refresh token revocation for user {UserId} still found active tokens after the maximum number of passes",
                userId);
        }

        /// <summary>
        /// Rotates the user's security stamp directly through the shared context, mirroring Identity's
        /// <c>UserManager.UpdateSecurityStampAsync</c> for this field: a new random stamp (Base32 of 20 random bytes,
        /// the same format as Identity's <c>NewSecurityStamp</c>) plus a new <c>ConcurrencyStamp</c>. JWT validation
        /// only compares SHA-256 hashes of the stamp, so any fresh value invalidates every issued access token.
        /// Retries on <see cref="DbUpdateConcurrencyException"/> with the reloaded user. The cached stamp is evicted in
        /// a <c>finally</c> block, even if rotation fails. Does nothing if the user no longer exists (their tokens are
        /// cascade-deleted and stamp validation fails closed for a missing user).
        /// </summary>
        /// <exception cref="InvalidOperationException">The stamp could not be rotated after all attempts.</exception>
        private async Task RotateSecurityStampAsync(Guid userId, HybridCache hybridCache, ILogger logger)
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

                    user.SecurityStamp = NewSecurityStamp();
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

                logger.LogError("Security stamp rotation failed for user {UserId} during session revocation", userId);
                throw new InvalidOperationException("Security stamp rotation failed during session revocation.");
            }
            finally
            {
                await hybridCache.RemoveAsync(CacheKeys.SecurityStamp(userId), CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Generates a new security stamp in the same format as ASP.NET Core Identity: 20 cryptographically random
    /// bytes encoded as RFC 4648 Base32 (uppercase, no padding; 32 characters).
    /// </summary>
    private static string NewSecurityStamp()
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = RandomNumberGenerator.GetBytes(20);
        var result = new StringBuilder(32);

        for (var offset = 0; offset < bytes.Length; offset += 5)
        {
            // 5 bytes = 40 bits = 8 Base32 characters; 20 bytes divide evenly, so no padding is needed.
            ulong chunk = 0;
            for (var i = 0; i < 5; i++)
            {
                chunk = (chunk << 8) | bytes[offset + i];
            }

            for (var shift = 35; shift >= 0; shift -= 5)
            {
                result.Append(alphabet[(int)((chunk >> shift) & 0x1F)]);
            }
        }

        return result.ToString();
    }
}
