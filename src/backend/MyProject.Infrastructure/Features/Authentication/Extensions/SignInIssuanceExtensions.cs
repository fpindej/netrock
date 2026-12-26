using Microsoft.EntityFrameworkCore;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Infrastructure.Features.Authentication.Extensions;

/// <summary>
/// Saves what a sign-in issues (a refresh token or a two-factor challenge) without outliving a session revocation
/// that runs at the same time.
/// </summary>
internal static class SignInIssuanceExtensions
{
    /// <param name="dbContext">The database context of the sign-in.</param>
    extension(MyProjectDbContext dbContext)
    {
        /// <summary>
        /// Saves <paramref name="issued"/>, then removes it again if the security stamp changed since the sign-in read
        /// the user: the password it checked, or the account itself, may no longer be valid. Not cancellable.
        /// <para>
        /// A stamp that is still unchanged after the save means that any revocation has yet to rotate it, and
        /// <see cref="RefreshTokenRevocationExtensions"/> looks for issued rows again after the rotation. The caller
        /// must not hand out the plaintext token before this method returns <c>true</c>.
        /// </para>
        /// </summary>
        /// <param name="user">The user as read by the sign-in.</param>
        /// <param name="issued">The new entity to save.</param>
        /// <returns><c>false</c> when the sign-in must be rejected.</returns>
        public async Task<bool> TrySaveIssuedAsync(ApplicationUser user, object issued)
        {
            dbContext.Add(issued);
            await dbContext.SaveChangesAsync(CancellationToken.None);

            // A projection, because a query for the entity would return the tracked, possibly stale user
            var currentStamp = await dbContext.Users
                .Where(u => u.Id == user.Id)
                .Select(u => u.SecurityStamp)
                .SingleOrDefaultAsync(CancellationToken.None);

            if (currentStamp is not null && currentStamp == user.SecurityStamp)
            {
                return true;
            }

            var entry = dbContext.Entry(issued);
            entry.State = EntityState.Deleted;
            try
            {
                await dbContext.SaveChangesAsync(CancellationToken.None);
            }
            catch (DbUpdateConcurrencyException ex) when (ex.Entries.Any(e => ReferenceEquals(e.Entity, issued)))
            {
                // The revocation already invalidated it, or it was deleted with the user
                entry.State = EntityState.Detached;
            }

            return false;
        }
    }
}
