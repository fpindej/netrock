using MyProject.Application.Identity;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Admin.Services;

/// <summary>
/// Guard that prevents permission escalation when setting a role's permissions
/// (<see cref="RoleManagementService"/>): a caller may only grant permissions they hold
/// themselves. Role assignment applies the same rule through
/// <see cref="UserAssignmentAuthority.EvaluateEscalation"/> instead. Held permissions are the caller's effective permission set in the
/// current tenant scope, resolved by <see cref="IRoleAuthorityResolver"/>; a platform-operator
/// role (<see cref="RoleAuthorityRules.IsPlatformOperatorRole"/>) yields the wildcard and
/// therefore every permission. The decision is made by <see cref="PermissionEvaluator.HoldsAll"/>.
/// </summary>
internal class PermissionEscalationGuard(
    IRoleAuthorityResolver roleAuthorityResolver,
    ITenantContext tenantContext)
{
    /// <summary>
    /// Verifies that the caller holds every permission in <paramref name="requiredPermissions"/>.
    /// Returns <see cref="Result.Success()"/> when the set is empty or fully covered; otherwise
    /// a forbidden failure carrying <paramref name="failureError"/>.
    /// </summary>
    /// <param name="callerUserId">The id of the user attempting the grant.</param>
    /// <param name="requiredPermissions">The permissions being granted.</param>
    /// <param name="failureError">The error returned when the caller does not hold all permissions.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    public async Task<Result> EnsureCallerHoldsAllAsync(Guid callerUserId,
        IReadOnlyCollection<string> requiredPermissions, Error failureError,
        CancellationToken cancellationToken = default)
    {
        if (requiredPermissions.Count == 0)
        {
            return Result.Success();
        }

        var callerAuthority = await roleAuthorityResolver.ResolveAsync(callerUserId, tenantContext.Current,
            cancellationToken);

        return PermissionEvaluator.HoldsAll(callerAuthority.Permissions, requiredPermissions)
            ? Result.Success()
            : Result.Failure(failureError, ErrorType.Forbidden);
    }
}
