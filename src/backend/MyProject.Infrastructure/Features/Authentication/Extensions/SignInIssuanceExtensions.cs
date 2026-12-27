using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using Npgsql;

namespace MyProject.Infrastructure.Features.Authentication.Extensions;

/// <summary>
/// Saves what a sign-in issues (a session with its refresh token, or a two-factor challenge) without outliving a
/// session revocation that runs at the same time.
/// </summary>
internal static class SignInIssuanceExtensions
{
    /// <param name="dbContext">The database context of the sign-in.</param>
    extension(MyProjectDbContext dbContext)
    {
        /// <summary>
        /// Check both Identity throttling and the durable incident before checking credentials or linking a login.
        /// Issuance rechecks the incident in case another request locked the account in the meantime.
        /// </summary>
        public async Task<bool> IsSignInBlockedAsync(UserManager<ApplicationUser> users, ApplicationUser user) =>
            await users.IsLockedOutAsync(user)
            || await dbContext.Set<AdministrativeLock>().AnyAsync(l => l.UserId == user.Id);

        /// <summary>
        /// Saves a two-factor challenge or the first refresh token and its session in one save.
        /// Recheck the account after saving to catch concurrent revocation. Never hand out
        /// credentials until this returns true.
        /// </summary>
        /// <param name="user">The account as read by the sign-in.</param>
        /// <param name="issued">A new refresh token or challenge.</param>
        /// <param name="utcNow">The current time for lockout checks.</param>
        /// <param name="verifiedSignInAt">
        /// When this sign-in verified the user's credentials interactively, or <c>null</c> for no proof. Only for a
        /// session-bound token; stored as <see cref="UserSession.VerifiedSignInAt"/>.
        /// </param>
        /// <returns>Whether the credential may be returned.</returns>
        public async Task<bool> TrySaveIssuedAsync(ApplicationUser user, object issued, DateTimeOffset utcNow,
            DateTimeOffset? verifiedSignInAt = null)
        {
            var session = issued switch
            {
                TwoFactorChallenge challenge when challenge.UserId == user.Id && verifiedSignInAt is null => null,
                RefreshToken token when token.UserId == user.Id && token.SessionId is { } id && id != Guid.Empty =>
                    new UserSession
                    {
                        Id = id,
                        UserId = user.Id,
                        CreatedAt = token.CreatedAt,
                        ExpiresAt = token.ExpiredAt,
                        IsPersistent = token.IsPersistent,
                        VerifiedSignInAt = NormalizeVerifiedSignIn(verifiedSignInAt, token.CreatedAt)
                    },
                _ => throw new ArgumentException("Expected a challenge or session-bound token for this account.", nameof(issued))
            };

            dbContext.Add(issued);
            if (session is not null)
            {
                dbContext.Add(session);
            }

            try
            {
                await dbContext.SaveChangesAsync(CancellationToken.None);
            }
            catch (DbUpdateException ex)
            {
                dbContext.Entry(issued).State = EntityState.Detached;
                if (session is not null)
                {
                    dbContext.Entry(session).State = EntityState.Detached;
                }

                if (!await dbContext.Users.AnyAsync(u => u.Id == user.Id, CancellationToken.None))
                {
                    return false;
                }

                // Replaying a committed save after losing its acknowledgement hits a unique key.
                // Verify the exact pair before continuing. A conflicting ID alone proves nothing.
                if (ex.InnerException is not PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }
                    || issued is not RefreshToken saved
                    || session is null
                    || await dbContext.CanRecoverIssuanceAsync(user.Id, saved, session.VerifiedSignInAt) is not { } usable)
                {
                    throw;
                }

                if (!usable)
                {
                    return false;
                }
            }

            // A projection, because a query for the entity would return the tracked, possibly stale user
            var current = await dbContext.Users
                .Where(u => u.Id == user.Id && !dbContext.Set<AdministrativeLock>().Any(l => l.UserId == u.Id))
                .Select(u => new { u.SecurityStamp, u.LockoutEnabled, u.LockoutEnd })
                .SingleOrDefaultAsync(CancellationToken.None);

            if (current is { SecurityStamp: not null }
                && current.SecurityStamp == user.SecurityStamp
                && !(current.LockoutEnabled && current.LockoutEnd >= utcNow))
            {
                return true;
            }

            // A concurrent revocation may already have invalidated the token. Remove
            // it separately so its concurrency conflict cannot undo session cleanup.
            await dbContext.RemoveIssuedAsync(issued);
            if (session is not null)
            {
                await dbContext.RemoveIssuedAsync(session);
            }

            return false;
        }

        // A missing pair is an unrelated conflict. A matching pair that was used or
        // revoked before the replay is a rejected sign-in, never a new credential.
        // The proof must match exactly: a pair committed with other proof is not this sign-in.
        private Task<bool?> CanRecoverIssuanceAsync(Guid userId, RefreshToken token, DateTime? verifiedSignInAt) =>
            (from t in dbContext.RefreshTokens
             join s in dbContext.Set<UserSession>() on t.SessionId equals s.Id
             where t.Id == token.Id && t.UserId == userId && t.Token == token.Token
                   && t.SessionId == token.SessionId && s.UserId == userId
                   && s.ExpiresAt == t.ExpiredAt && s.IsPersistent == t.IsPersistent
                   && s.VerifiedSignInAt == verifiedSignInAt
             select (bool?)(!t.IsUsed && !t.IsInvalidated && s.RevokedAt == null))
            .SingleOrDefaultAsync(CancellationToken.None);

        /// <summary>
        /// Caps the proof at the session's creation time and floors it to PostgreSQL's microsecond precision, so the
        /// tracked session, the stored row and a lost-commit replay all hold the same value whatever the driver does
        /// with finer ticks. Never rounds up: proof only ages.
        /// </summary>
        private static DateTime? NormalizeVerifiedSignIn(DateTimeOffset? verifiedSignInAt, DateTime createdAt)
        {
            if (verifiedSignInAt is not { } verified)
            {
                return null;
            }

            var ticks = Math.Min(verified.UtcTicks, createdAt.Ticks);
            return new DateTime(ticks - ticks % TimeSpan.TicksPerMicrosecond, DateTimeKind.Utc);
        }

        private async Task RemoveIssuedAsync(object issued)
        {
            var entry = dbContext.Entry(issued);
            entry.State = EntityState.Deleted;
            try
            {
                await dbContext.SaveChangesAsync(CancellationToken.None);
            }
            catch (DbUpdateConcurrencyException ex) when (ex.Entries.Any(e => ReferenceEquals(e.Entity, issued)))
            {
                // Invalidated by the revocation or deleted with the user.
            }
            finally
            {
                entry.State = EntityState.Detached;
            }
        }
    }
}
