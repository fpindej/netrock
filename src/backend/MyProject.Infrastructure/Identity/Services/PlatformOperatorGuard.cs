using System.Linq.Expressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// Database-backed <see cref="IPlatformOperatorGuard"/>. Uses the scoped DbContext, so it
/// participates in the caller's transaction. Assignments are joined to roles by role id.
/// </summary>
internal sealed class PlatformOperatorGuard(MyProjectDbContext dbContext) : IPlatformOperatorGuard
{
    /// <summary>
    /// The single definition of a platform-operator role. Today an operator is any holder of a
    /// role that grants all permissions; PR 5 (role scope) narrows this to
    /// <c>Scope == Platform &amp;&amp; GrantsAllPermissions</c>.
    /// </summary>
    private static readonly Expression<Func<ApplicationRole, bool>> IsPlatformOperatorRole =
        r => r.GrantsAllPermissions;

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
            .Where(IsPlatformOperatorRole)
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
    /// operator assignment outside the capture's exclusion still exists.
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

        return await remaining.AnyAsync(cancellationToken);
    }

    /// <summary>
    /// All role assignments whose role is a platform-operator role, joined by role id.
    /// </summary>
    private IQueryable<IdentityUserRole<Guid>> OperatorAssignments() =>
        dbContext.UserRoles.Join(
            dbContext.Roles.Where(IsPlatformOperatorRole),
            ur => ur.RoleId,
            r => r.Id,
            (ur, _) => ur);
}
