using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using MyProject.Application.Caching.Constants;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Infrastructure.Features.Authentication.Extensions;

/// <summary>
/// Security stamp rotation for the holders of a role. Access tokens carry the permissions they
/// were issued with, so a change to what a role grants (its permission claims, scope or grants-all
/// flag) must invalidate the access tokens of everyone holding it.
/// <para>
/// The rotation is split in two so callers can make it atomic with the role change: the role
/// holder rotation saves new stamps inside the transaction <see cref="CommitRoleChangeAsync"/>
/// opens for the role change, and the cache eviction runs only after that transaction committed,
/// so a concurrent request cannot cache a stamp the commit is about to replace. Refresh tokens are
/// kept: clients silently re-authenticate and receive tokens with the role's new permissions
/// instead of being signed out.
/// </para>
/// </summary>
internal static class SecurityStampRotationExtensions
{
    /// <summary>
    /// Number of attempts <see cref="CommitRoleChangeAsync"/> makes before a change that keeps
    /// conflicting with concurrent writes fails.
    /// </summary>
    private const int MaxRoleChangeAttempts = 3;

    /// <summary>
    /// Number of holders <see cref="RotateRoleHolderStampsAsync"/> reads and saves together. A
    /// concurrent write to a holder only conflicts when it lands between the read and the save of
    /// that holder's chunk, so this bounds the window however many users hold the role.
    /// </summary>
    private const int HolderChunkSize = 500;

    /// <summary>
    /// Number of saves <see cref="RotateRoleHolderStampsAsync"/> makes of one chunk, reading its
    /// holders again after each conflict, before the conflict fails the attempt.
    /// </summary>
    private const int MaxChunkSaveAttempts = 3;

    /// <param name="dbContext">The database context the role change runs in (shared with Identity).</param>
    extension(MyProjectDbContext dbContext)
    {
        /// <summary>
        /// Commits a role change together with the holder stamp rotation it runs through
        /// <see cref="RotateRoleHolderStampsAsync"/>. Each attempt runs inside the retrying execution
        /// strategy, in its own transaction, from a clean change tracker: <paramref name="stageChange"/>
        /// reads what it needs and stages the change as tracked entity changes, the rotation saves
        /// them inside the transaction as it goes, and whatever is still pending is saved before the
        /// commit, so the role change never commits without the rotation.
        /// <para>
        /// A holder row written concurrently (a failed sign-in, a profile edit) is handled inside
        /// the rotation, which reads and saves only that holder's chunk again. A conflict with any
        /// other concurrent write (the role row or its claims), or a chunk that keeps conflicting,
        /// fails the attempt with <see cref="DbUpdateConcurrencyException"/> and rolls it back. The
        /// change is then staged again from fresh rows, up to <see cref="MaxRoleChangeAttempts"/>
        /// attempts, and only when every attempt conflicts does the exception reach the caller. The
        /// change tracker is cleared after every failed attempt, so nothing a failed attempt staged
        /// reaches a later save on the shared context.
        /// </para>
        /// </summary>
        /// <typeparam name="TResult">What the committed attempt reports, such as the rotated user ids.</typeparam>
        /// <param name="stageChange">
        /// Stages the change, saving nothing itself except through
        /// <see cref="RotateRoleHolderStampsAsync"/>; runs once per attempt.
        /// </param>
        /// <param name="cancellationToken">
        /// A token to cancel the change before it commits. The commit itself ignores it, so a
        /// cancellation never leaves the caller unsure whether the change committed.
        /// </param>
        /// <param name="isolationLevel">
        /// The isolation level of each attempt's transaction on a relational provider, or <c>null</c>
        /// for the provider default. With <see cref="IsolationLevel.Serializable"/>, PostgreSQL aborts
        /// an attempt that raced another serializable transaction as a transient failure, which the
        /// retrying execution strategy re-runs from fresh rows; when its retries run out, the
        /// strategy's <see cref="Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException"/> reaches the caller.
        /// </param>
        /// <returns>The result of the committed attempt.</returns>
        /// <exception cref="DbUpdateConcurrencyException">Every attempt conflicted with a concurrent change.</exception>
        public async Task<TResult> CommitRoleChangeAsync<TResult>(Func<Task<TResult>> stageChange,
            CancellationToken cancellationToken, IsolationLevel? isolationLevel = null)
        {
            var strategy = dbContext.Database.CreateExecutionStrategy();

            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await strategy.ExecuteAsync(async () =>
                    {
                        // Every attempt, including the strategy's own retries after a transient
                        // failure, reads fresh rows instead of the entities an earlier attempt loaded
                        dbContext.ChangeTracker.Clear();

                        // The InMemory test provider is not relational and ignores transactions
                        await using var transaction = isolationLevel is { } level && dbContext.Database.IsRelational()
                            ? await dbContext.Database.BeginTransactionAsync(level, cancellationToken)
                            : await dbContext.Database.BeginTransactionAsync(cancellationToken);

                        var result = await stageChange();
                        await dbContext.SaveChangesAsync(cancellationToken);
                        // Not cancellable: a cancellation during the commit could leave the caller
                        // unsure whether the change committed, and so skip its post-commit steps
                        await transaction.CommitAsync(CancellationToken.None);

                        return result;
                    });
                }
                catch (DbUpdateConcurrencyException) when (attempt < MaxRoleChangeAttempts)
                {
                    dbContext.ChangeTracker.Clear();
                }
                catch
                {
                    dbContext.ChangeTracker.Clear();
                    throw;
                }
            }
        }

        /// <summary>
        /// Gives every holder of the role a new security stamp and concurrency stamp, mirroring
        /// Identity's <c>UserManager.UpdateSecurityStampAsync</c> for these fields. Call it only from
        /// the <c>stageChange</c> of <see cref="CommitRoleChangeAsync"/>: it saves inside that
        /// transaction, and outside one each chunk would commit on its own.
        /// <para>
        /// Holders are rotated in chunks of <see cref="HolderChunkSize"/> in id order (the same row
        /// lock order for concurrent role changes), each read right before its save; the first save
        /// also carries what the role change staged so far. The holders' concurrency stamps guard
        /// every save, so a concurrent change to a holder is never overwritten: it fails the save
        /// of its chunk with <see cref="DbUpdateConcurrencyException"/>, which rolls back only that
        /// save, and the chunk is read and saved again, up to <see cref="MaxChunkSaveAttempts"/>
        /// saves. A write only conflicts when it lands between one chunk's read and save, so routine
        /// holder traffic cannot block a change to a widely held role. A conflict with
        /// anything but a holder, or a chunk that keeps conflicting, reaches
        /// <see cref="CommitRoleChangeAsync"/>, which restarts the change from fresh rows. Saved
        /// holders are detached, so the change tracker stays small for a widely held role.
        /// </para>
        /// </summary>
        /// <param name="roleId">The role whose holders are rotated.</param>
        /// <param name="cancellationToken">A token to cancel the rotation before it commits.</param>
        /// <returns>
        /// The ids of the rotated users, whose cached stamps and profiles the caller evicts after
        /// the commit.
        /// </returns>
        public async Task<IReadOnlyList<Guid>> RotateRoleHolderStampsAsync(Guid roleId,
            CancellationToken cancellationToken)
        {
            var holderIds = await dbContext.UserRoles
                .Where(ur => ur.RoleId == roleId)
                .Select(ur => ur.UserId)
                .ToListAsync(cancellationToken);
            holderIds.Sort();

            var rotated = new List<Guid>(holderIds.Count);
            foreach (var chunk in holderIds.Chunk(HolderChunkSize))
            {
                rotated.AddRange(await dbContext.RotateHolderChunkAsync(chunk, cancellationToken));
            }

            return rotated;
        }

        /// <summary>
        /// Reads one chunk of holders, gives them new stamps and saves, reading the chunk again
        /// after a conflict with one of its holders. A holder deleted in the meantime is no longer
        /// read and so not rotated.
        /// </summary>
        /// <param name="holderIds">The ids of the chunk's holders.</param>
        /// <param name="cancellationToken">A token to cancel the save.</param>
        /// <returns>The ids of the holders rotated by the successful save.</returns>
        private async Task<IReadOnlyList<Guid>> RotateHolderChunkAsync(Guid[] holderIds,
            CancellationToken cancellationToken)
        {
            for (var attempt = 1; ; attempt++)
            {
                var holders = await dbContext.Users
                    .Where(u => holderIds.Contains(u.Id))
                    .ToListAsync(cancellationToken);

                foreach (var holder in holders)
                {
                    holder.SecurityStamp = NewSecurityStamp();
                    holder.ConcurrencyStamp = Guid.NewGuid().ToString();
                }

                try
                {
                    await dbContext.SaveChangesAsync(cancellationToken);
                    dbContext.DetachHolders(holders);
                    return holders.Select(u => u.Id).ToList();
                }
                catch (DbUpdateConcurrencyException exception) when (attempt < MaxChunkSaveAttempts
                                                                     && exception.Entries.Count > 0
                                                                     && exception.Entries.All(e => e.Entity is ApplicationUser))
                {
                    // The failed save was rolled back to its savepoint, while the rest of the role
                    // change it carried stays staged for the next save. Only the holders are read
                    // again, so the next save compares against their current concurrency stamps.
                    dbContext.DetachHolders(holders);
                }
            }
        }

        /// <summary>
        /// Stops tracking the given holders, whatever their state.
        /// </summary>
        private void DetachHolders(IEnumerable<ApplicationUser> holders)
        {
            foreach (var holder in holders)
            {
                dbContext.Entry(holder).State = EntityState.Detached;
            }
        }
    }

    /// <param name="hybridCache">The cache holding user profiles and hashed security stamps.</param>
    extension(HybridCache hybridCache)
    {
        /// <summary>
        /// Evicts the cached security stamp and profile of each user, so JWT validation and the
        /// profile endpoints read the rotated user from the database. Call it only after the
        /// rotation committed. Not cancellable: a client disconnect after the commit must not leave
        /// a stale stamp cached.
        /// </summary>
        /// <param name="userIds">The users whose stamps were rotated; duplicates are evicted once.</param>
        public async Task EvictUserAuthCachesAsync(IEnumerable<Guid> userIds)
        {
            foreach (var userId in userIds.Distinct())
            {
                await hybridCache.RemoveAsync(CacheKeys.SecurityStamp(userId), CancellationToken.None);
                await hybridCache.RemoveAsync(CacheKeys.User(userId), CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Generates a new security stamp in the same format as ASP.NET Core Identity: 20 cryptographically random
    /// bytes encoded as RFC 4648 Base32 (uppercase, no padding; 32 characters).
    /// </summary>
    internal static string NewSecurityStamp()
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
