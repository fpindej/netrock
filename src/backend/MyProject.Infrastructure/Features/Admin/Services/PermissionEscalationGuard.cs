using MyProject.Application.Identity;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Admin.Services;

/// <summary>
/// Guard that prevents permission escalation when setting a role's permissions
/// (<see cref="RoleManagementService"/>): a caller may only grant permissions they hold
/// themselves. Role assignment applies the same rule through
/// <see cref="UserAssignmentAuthority.EvaluateEscalation"/>. Only the caller's live platform grants count:
/// the mutation passes the authority it resolved inside its own transaction attempt, after locking the
/// caller's account row, so a retry never decides on an authority read by an earlier attempt.
/// </summary>
internal static class PermissionEscalationGuard
{
    /// <summary>
    /// Verifies that <paramref name="caller"/> holds every permission in <paramref name="requiredPermissions"/>.
    /// Returns <see cref="Result.Success()"/> when the set is empty or fully covered; otherwise
    /// a forbidden failure carrying <paramref name="failureError"/>.
    /// </summary>
    /// <param name="caller">The caller's platform authority, resolved in the current transaction attempt.</param>
    /// <param name="requiredPermissions">The permissions being granted.</param>
    /// <param name="failureError">The error returned when the caller does not hold all permissions.</param>
    public static Result EnsureCallerHoldsAll(UserAuthority caller, IReadOnlyCollection<string> requiredPermissions,
        Error failureError)
        => requiredPermissions.Count == 0 || PermissionEvaluator.HoldsAll(caller.Permissions, requiredPermissions)
            ? Result.Success()
            : Result.Failure(failureError, ErrorType.Forbidden);
}
