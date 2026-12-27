using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using MyProject.Infrastructure.Features.Authentication.Configurations;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;
using Npgsql;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// Database-backed <see cref="IPlatformOperatorGuard"/>. Uses the scoped DbContext, so it
/// participates in the caller's transaction. Assignments are joined to roles by role id. Operator
/// roles are those matching <see cref="RoleAuthorityRules.IsPlatformOperatorRoleExpression"/>, so a
/// grants-all flag on a tenant-scope role never counts.
/// <para>
/// Check every affected assignment, but count only confirmed accounts without outstanding invitations or administrative locks
/// as replacements. Any future operation that reverses confirmation or reopens an invitation must
/// run both guard checks in its serializable transaction on every attempt.
/// </para>
/// <para>
/// LockoutEnd alone cannot distinguish administrative locks from temporary login throttling.
/// Counting failed sign-ins against eligibility would let an outsider block operator changes.
/// </para>
/// </summary>
internal sealed class PlatformOperatorGuard(MyProjectDbContext dbContext) : IPlatformOperatorGuard
{
    /// <summary>
    /// How long any single lock wait of a guarded transaction may last: the gate, then every row lock that follows.
    /// Holders finish in milliseconds, so a longer wait means a stuck or slow holder. Kept well below the
    /// retrying execution strategy's budget, so one stuck holder cannot keep a queue of operator changes waiting.
    /// </summary>
    internal const int LockTimeoutMilliseconds = 5000;

    /// <summary>
    /// EXCLUSIVE conflicts with itself and with writes, never with plain reads. Neither SET LOCAL nor LOCK TABLE takes
    /// a snapshot, so a SERIALIZABLE caller that waits still reads what the previous holder committed. SET LOCAL ends
    /// with the transaction, so the bound applies to every later lock wait of this attempt and to nothing else.
    /// </summary>
    private static readonly string LockGateSql = "SET LOCAL lock_timeout = " + LockTimeoutMilliseconds
        + "; LOCK TABLE " + AdministrativeLockConfiguration.QualifiedTableName + " IN EXCLUSIVE MODE";

    /// <summary>
    /// Whether a statement of a guarded transaction gave up waiting for a lock after <see cref="LockTimeoutMilliseconds"/>.
    /// PostgreSQL reports it as transient, so callers must catch it inside the execution strategy delegate and fail
    /// with a conflict, or the strategy spends its whole retry budget waiting on the same holder. EF wraps the error in a
    /// <see cref="DbUpdateException"/> when it comes from SaveChanges. The transaction is aborted and rolls back.
    /// </summary>
    /// <param name="exception">The exception thrown inside the guarded transaction.</param>
    /// <returns><c>true</c> for PostgreSQL SQLSTATE 55P03.</returns>
    internal static bool IsLockTimeout(Exception exception) =>
        (exception as PostgresException ?? (exception as DbUpdateException)?.InnerException as PostgresException)
            is { SqlState: PostgresErrorCodes.LockNotAvailable };

    /// <inheritdoc />
    public async Task SerializeOperatorChangesAsync(CancellationToken cancellationToken)
    {
        if (!dbContext.Database.IsRelational())
        {
            return;
        }

        if (dbContext.Database.CurrentTransaction is null)
        {
            // Outside a transaction the lock would end with the statement and serialize nothing
            throw new InvalidOperationException("The platform operator gate must be taken inside a transaction.");
        }

        await dbContext.Database.ExecuteSqlRawAsync(LockGateSql, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Result<PlatformOperatorCapture>> CaptureForUserDeletionAsync(Guid userId,
        Error lastOperatorError, CancellationToken cancellationToken = default)
    {
        var holdsOperatorRole = await IsOperatorAsync(userId, cancellationToken);

        var capture = new PlatformOperatorCapture(userId, RoleId: null, holdsOperatorRole, lastOperatorError);
        return await InvariantHoldsAsync(capture, cancellationToken)
            ? Result<PlatformOperatorCapture>.Success(capture)
            : Result<PlatformOperatorCapture>.Failure(lastOperatorError);
    }

    /// <inheritdoc />
    public async Task<Result<PlatformOperatorCapture>> CaptureForRoleRemovalAsync(Guid userId, Guid roleId,
        Error lastOperatorError, CancellationToken cancellationToken = default)
    {
        var isOperatorRole = await dbContext.Roles
            .Where(r => r.Id == roleId)
            .Where(RoleAuthorityRules.IsPlatformOperatorRoleExpression)
            .AnyAsync(cancellationToken);

        var capture = new PlatformOperatorCapture(userId, roleId, isOperatorRole, lastOperatorError);
        return await InvariantHoldsAsync(capture, cancellationToken)
            ? Result<PlatformOperatorCapture>.Success(capture)
            : Result<PlatformOperatorCapture>.Failure(lastOperatorError);
    }

    /// <inheritdoc />
    public async Task<Result> CheckAdministrativeLockAsync(Guid userId, Error lastOperatorError,
        CancellationToken cancellationToken = default)
    {
        // Both operations exclude every assignment of the target account.
        return await CaptureForUserDeletionAsync(userId, lastOperatorError, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> IsOperatorAsync(Guid userId, CancellationToken cancellationToken) =>
        OperatorAssignments(dbContext).AnyAsync(a => a.UserId == userId, cancellationToken);

    /// <inheritdoc />
    public Task<bool> IsEligibleOperatorAsync(Guid userId, CancellationToken cancellationToken) =>
        OperatorAssignments(dbContext).Where(a => a.UserId == userId)
            .Join(EligibleUsers(), a => a.UserId, u => u.Id, (a, _) => a)
            .AnyAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<Result> RecheckAsync(PlatformOperatorCapture capture,
        CancellationToken cancellationToken = default)
    {
        return await InvariantHoldsAsync(capture, cancellationToken)
            ? Result.Success()
            : Result.Failure(capture.LastOperatorError);
    }

    /// <summary>
    /// Returns <c>true</c> when the capture does not touch an operator assignment, or when an
    /// operator assignment of an eligible user outside the capture's exclusion still exists.
    /// </summary>
    private async Task<bool> InvariantHoldsAsync(PlatformOperatorCapture capture, CancellationToken cancellationToken)
    {
        if (!capture.AffectsOperator)
        {
            return true;
        }

        var userId = capture.UserId;
        var remaining = OperatorAssignments(dbContext);
        remaining = capture.RoleId is { } roleId
            ? remaining.Where(a => a.UserId != userId || a.RoleId != roleId)
            : remaining.Where(a => a.UserId != userId);

        return await remaining
            .Join(EligibleUsers(), a => a.UserId, u => u.Id, (a, _) => a)
            .AnyAsync(cancellationToken);
    }

    /// <summary>
    /// Accounts that count as eligible operators when they hold an operator assignment: confirmed email, no pending
    /// invitation and no administrative lock.
    /// </summary>
    private IQueryable<ApplicationUser> EligibleUsers() =>
        dbContext.Users.Where(u => u.EmailConfirmed && u.InvitedAt == null
            && !dbContext.Set<AdministrativeLock>().Any(l => l.UserId == u.Id));

    /// <summary>
    /// All role assignments whose role is a platform-operator role, joined by role id.
    /// </summary>
    internal static IQueryable<IdentityUserRole<Guid>> OperatorAssignments(MyProjectDbContext dbContext) =>
        dbContext.UserRoles.Join(
            dbContext.Roles.Where(RoleAuthorityRules.IsPlatformOperatorRoleExpression),
            ur => ur.RoleId,
            r => r.Id,
            (ur, _) => ur);
}
