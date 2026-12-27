using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;
using Npgsql;

namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>
/// Every owner must transfer ownership before deletion, even in a suspended workspace.
/// Inside the caller's transaction, lock the account and then its memberships in
/// (TenantId, Id) order. No workspace lock is needed because ownership never changes.
/// </summary>
internal sealed class AccountMembershipGuard(MyProjectDbContext dbContext)
{
    /// <summary>
    /// How many times a deletion runs before a membership that keeps appearing concurrently fails it
    /// with the caller's stable deletion error.
    /// </summary>
    internal const int MaxDeletionAttempts = 3;

    /// <summary>
    /// Whether deleting the account row failed because a membership committed after the attempt's
    /// snapshot. The attempt has rolled back, and a fresh attempt sees the membership.
    /// </summary>
    /// <param name="exception">The exception thrown while saving the account deletion.</param>
    /// <returns><c>true</c> for a violation of the membership's account foreign key.</returns>
    /// <remarks>PostgreSQL 18 reports a RESTRICT violation as 23001; earlier servers report 23503.</remarks>
    internal static bool IsMembershipAddedConcurrently(DbUpdateException exception) =>
        exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.RestrictViolation or PostgresErrorCodes.ForeignKeyViolation,
            ConstraintName: AccountForeignKey
        };

    private const string AccountForeignKey = "FK_WorkspaceMemberships_Users_UserId";

    /// <summary>Checks and removes memberships inside the serializable account deletion transaction.</summary>
    /// <param name="userId">Target account.</param>
    /// <param name="ownerError">Error for accounts that own any workspace.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>Success or a refusal before any membership changes.</returns>
    public async Task<Result> RemoveForAccountDeletionAsync(Guid userId, Error ownerError,
        CancellationToken cancellationToken = default)
    {
        if (!dbContext.Database.IsRelational())
        {
            return await RemoveWithoutLocksAsync(userId, ownerError, cancellationToken);
        }

        // Bind before the first membership read on every deletion attempt, including FK retries.
        await DirectoryTransaction.BindDeletionAsync(dbContext, userId, cancellationToken);

        // A membership insert takes a key-share lock on the account row through its foreign key,
        // so this lock holds new memberships back until the deletion commits or rolls back.
        await dbContext.Database.ExecuteSqlAsync(
            $"""SELECT 1 FROM auth."Users" WHERE "Id" = {userId} FOR UPDATE""", cancellationToken);

        // Untracked, so an instance the shared context already tracks cannot supply stale flags.
        // Under SERIALIZABLE, locking a membership changed after the snapshot fails as transient.
        var memberships = await dbContext.Set<WorkspaceMembership>()
            .FromSql($"""
                SELECT * FROM auth."WorkspaceMemberships" WHERE "UserId" = {userId}
                ORDER BY "TenantId", "Id" FOR UPDATE
                """)
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        if (memberships.Any(m => m.IsOwner))
        {
            return Result.Failure(ownerError);
        }

        // Written immediately rather than staged with the account row, so nothing stays pending on
        // the shared context if a later step fails. Role assignments cascade.
        await dbContext.Set<WorkspaceMembership>()
            .Where(m => m.UserId == userId)
            .ExecuteDeleteAsync(cancellationToken);
        DetachDeleted(memberships.Select(m => (m.TenantId, m.Id)).ToHashSet());
        return Result.Success();
    }

    /// <summary>
    /// Stops tracking deleted memberships and their assignments, which the set-based delete bypassed,
    /// so deleting the account row cannot trip over a severed required relationship.
    /// </summary>
    private void DetachDeleted(HashSet<(Guid TenantId, Guid Id)> deleted)
    {
        var stale = dbContext.ChangeTracker.Entries<WorkspaceMembership>()
            .Where(e => deleted.Contains((e.Entity.TenantId, e.Entity.Id)))
            .Cast<EntityEntry>()
            .Concat(dbContext.ChangeTracker.Entries<WorkspaceRoleAssignment>()
                .Where(e => deleted.Contains((e.Entity.TenantId, e.Entity.MembershipId))))
            .ToList();
        foreach (var entry in stale)
        {
            entry.State = EntityState.Detached;
        }
    }

    /// <summary>
    /// The same decision for the non-relational test provider, which supports neither row locks nor
    /// set-based deletes.
    /// </summary>
    private async Task<Result> RemoveWithoutLocksAsync(Guid userId, Error ownerError,
        CancellationToken cancellationToken)
    {
        var memberships = await dbContext.Set<WorkspaceMembership>()
            .Where(m => m.UserId == userId)
            .ToListAsync(cancellationToken);

        if (memberships.Any(m => m.IsOwner))
        {
            return Result.Failure(ownerError);
        }

        dbContext.RemoveRange(memberships);
        await dbContext.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}
