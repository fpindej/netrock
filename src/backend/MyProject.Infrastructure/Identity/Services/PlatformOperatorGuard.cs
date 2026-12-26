using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// Database-backed <see cref="IPlatformOperatorGuard"/>. Uses the scoped DbContext, so it
/// participates in the caller's transaction. Assignments are joined to roles by role id. Operator
/// roles are those matching <see cref="RoleAuthorityRules.IsPlatformOperatorRoleExpression"/>, so a
/// grants-all flag on a tenant-scope role never counts.
/// <para>
/// Check every affected assignment, but count only confirmed accounts without pending invitations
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
    /// <inheritdoc />
    public async Task<Result<PlatformOperatorCapture>> CaptureForUserDeletionAsync(Guid userId,
        Error lastOperatorError, CancellationToken cancellationToken = default)
    {
        var holdsOperatorRole = await OperatorAssignments()
            .AnyAsync(a => a.UserId == userId, cancellationToken);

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
        var remaining = OperatorAssignments();
        remaining = capture.RoleId is { } roleId
            ? remaining.Where(a => a.UserId != userId || a.RoleId != roleId)
            : remaining.Where(a => a.UserId != userId);

        return await remaining
            .Join(dbContext.Users.Where(u => u.EmailConfirmed && u.InvitedAt == null),
                a => a.UserId,
                u => u.Id,
                (a, _) => a)
            .AnyAsync(cancellationToken);
    }

    /// <summary>
    /// All role assignments whose role is a platform-operator role, joined by role id.
    /// </summary>
    private IQueryable<IdentityUserRole<Guid>> OperatorAssignments() =>
        dbContext.UserRoles.Join(
            dbContext.Roles.Where(RoleAuthorityRules.IsPlatformOperatorRoleExpression),
            ur => ur.RoleId,
            r => r.Id,
            (ur, _) => ur);
}
