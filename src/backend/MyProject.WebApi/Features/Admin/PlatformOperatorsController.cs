using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Features.Admin;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Tenancy;
using MyProject.WebApi.Authorization;
using MyProject.WebApi.Features.Admin.Dtos.PlatformOperators;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Admin;

/// <summary>
/// Peer recovery of administratively locked platform operators. The acting operator is always the account and
/// session of the validated access token; the service checks every eligibility rule against the database.
/// </summary>
[Route("api/v1/admin/platform-operators")]
[Tags("PlatformOperators")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class PlatformOperatorsController(IPlatformOperatorRecoveryService recoveryService) : ApiController
{
    /// <summary>
    /// Lists the other platform operators under an administrative lock.
    /// </summary>
    /// <remarks>
    /// Only for another platform operator with confirmed email, no pending invitation, no administrative lock, and a
    /// local verified sign-in of this session less than 15 minutes old. Refreshing the session does not renew it.
    /// Returns user IDs, lock IDs and lock times for verified operators, ordered by lock time, then user ID.
    /// </remarks>
    /// <returns>The locked operators with their current lock IDs</returns>
    /// <response code="200">Returns the locked platform operators</response>
    /// <response code="401">If the user is not authenticated or the session changed (auth_not_authenticated), or the account no longer exists (auth_user_not_found)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions), is not an eligible platform operator (operator_recovery_not_eligible), or must sign in again (operator_recovery_reauthentication_required)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpGet("locks")]
    [RequirePermission(AppPermissions.PlatformOperators.Recover)]
    [ProducesResponseType(typeof(IReadOnlyList<LockedPlatformOperatorResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<LockedPlatformOperatorResponse>>> ListLockedOperators(
        CancellationToken cancellationToken)
    {
        var result = await recoveryService.GetLockedOperatorsAsync(cancellationToken);
        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Ok(result.Value.Select(o => o.ToResponse()).ToList());
    }

    /// <summary>
    /// Releases a platform operator's administrative lock as a peer operator.
    /// </summary>
    /// <remarks>
    /// The caller must be eligible as for the list, and the lock must be the operator's current one, so a later lock
    /// is never released. Ordinary unlock still refuses operators. Old sessions stay revoked: the operator signs in
    /// again with their existing factors. One permanent audit event records the caller, the operator and the lock.
    /// </remarks>
    /// <param name="id">The locked operator's user ID</param>
    /// <param name="lockId">The current lock ID from the list</param>
    /// <returns>No content on success</returns>
    /// <response code="204">The lock was released</response>
    /// <response code="400">If the operator is the caller (operator_recovery_self_action)</response>
    /// <response code="401">If the user is not authenticated or the session changed (auth_not_authenticated), or the account no longer exists (auth_user_not_found)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions), is not an eligible platform operator (operator_recovery_not_eligible), or must sign in again (operator_recovery_reauthentication_required)</response>
    /// <response code="404">If no platform operator holds this lock (operator_recovery_lock_not_found)</response>
    /// <response code="409">Another account change is in progress. Try again (admin_account_change_busy).</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpPost("{id:guid}/locks/{lockId:guid}/recover")]
    [RequirePermission(AppPermissions.PlatformOperators.Recover)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> RecoverOperator(Guid id, Guid lockId, CancellationToken cancellationToken)
    {
        var result = await recoveryService.RecoverAsync(id, lockId, cancellationToken);
        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }
}
