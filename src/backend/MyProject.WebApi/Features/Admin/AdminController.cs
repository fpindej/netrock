using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Features.Admin;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Tenancy;
using MyProject.WebApi.Authorization;
using MyProject.WebApi.Features.Admin.Dtos;
using MyProject.WebApi.Features.Admin.Dtos.AssignRole;
using MyProject.WebApi.Features.Admin.Dtos.CreateRole;
using MyProject.WebApi.Features.Admin.Dtos.CreateUser;
using MyProject.WebApi.Features.Admin.Dtos.DisableTwoFactor;
using MyProject.WebApi.Features.Admin.Dtos.ListUsers;
using MyProject.WebApi.Features.Admin.Dtos.SetPermissions;
using MyProject.WebApi.Features.Admin.Dtos.SetRolePosition;
using MyProject.WebApi.Features.Admin.Dtos.UpdateRole;
using MyProject.WebApi.Features.Audit;
using MyProject.WebApi.Features.Audit.Dtos.ListAuditEvents;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Admin;

/// <summary>
/// Administrative endpoints for managing users and roles.
/// Individual actions are protected by permission-based authorization via <see cref="RequirePermissionAttribute"/>.
/// Role hierarchy and self-action protection are enforced at the service layer.
/// </summary>
[Tags("Admin")]
public class AdminController(IAdminService adminService, IRoleManagementService roleManagementService, IUserContext userContext) : ApiController
{
    /// <summary>
    /// Gets a paginated list of all users, optionally filtered and ordered.
    /// </summary>
    /// <param name="request">Pagination, filter and order parameters</param>
    /// <returns>A paginated list of users with admin-level details</returns>
    /// <response code="200">Returns the paginated user list</response>
    /// <response code="400">If validation fails (validation_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpGet("users")]
    [RequirePermission(AppPermissions.PlatformUsers.View)]
    [ProducesResponseType(typeof(ListUsersResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<ListUsersResponse>> ListUsers(
        [FromQuery] ListUsersRequest request,
        CancellationToken cancellationToken)
    {
        var canViewPii = userContext.HasPermission(AppPermissions.PlatformUsers.ViewPii);

        var result = await adminService.GetUsersAsync(
            request.PageNumber, request.PageSize, canViewPii, request.Search, request.Sort,
            request.PendingInvitationsOnly, cancellationToken);

        var response = result.ToResponse();

        if (!canViewPii)
        {
            response = response.WithMaskedPii(userContext.AuthenticatedUserId);
        }

        return Ok(response);
    }

    /// <summary>
    /// Gets a single user by ID with full admin-level details.
    /// </summary>
    /// <param name="id">The user ID</param>
    /// <returns>The user's admin-level details</returns>
    /// <response code="200">Returns the user details</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If no user has this ID (admin_user_not_found)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpGet("users/{id:guid}")]
    [RequirePermission(AppPermissions.PlatformUsers.View)]
    [ProducesResponseType(typeof(AdminUserResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AdminUserResponse>> GetUser(Guid id, CancellationToken cancellationToken)
    {
        var result = await adminService.GetUserByIdAsync(id, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        var response = result.Value.ToResponse();

        if (id != userContext.AuthenticatedUserId && !userContext.HasPermission(AppPermissions.PlatformUsers.ViewPii))
        {
            response = response.WithMaskedPii();
        }

        return Ok(response);
    }

    /// <summary>
    /// Gets what the caller may do with a user's roles and account.
    /// </summary>
    /// <remarks>
    /// Gets what the caller may do with a user's roles and account: how their ranks compare
    /// (<c>relation</c>), the roles the user holds with whether the caller may remove each
    /// (<c>currentRoles</c>), the roles the caller may assign with why not (<c>assignableRoles</c>, only
    /// for callers holding platform.users.assign_roles) and the account flags (<c>canManage</c>,
    /// <c>canAssignRoles</c>, <c>canManageTwoFactor</c>, <c>canViewAuditTrail</c>). Computed by the same
    /// rules the user endpoints enforce. Roles are ordered by rank, highest first, then by name (ordinal).
    /// Not cached: it reflects role changes on the next request.
    /// </remarks>
    /// <param name="id">The user ID</param>
    /// <returns>The caller's authority over the user's roles</returns>
    /// <response code="200">Returns the role assignment</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If no user has this ID (admin_user_not_found)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpGet("users/{id:guid}/role-assignment")]
    [RequirePermission(AppPermissions.PlatformUsers.View)]
    [ProducesResponseType(typeof(UserRoleAssignmentResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UserRoleAssignmentResponse>> GetUserRoleAssignment(Guid id,
        CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var result = await adminService.GetUserRoleAssignmentAsync(callerUserId, id, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Ok(result.Value.ToResponse());
    }

    /// <summary>
    /// Assigns a role to a user.
    /// </summary>
    /// <remarks>
    /// The caller must outrank the target user and can only assign roles below their own rank.
    /// </remarks>
    /// <param name="id">The user ID</param>
    /// <param name="request">The role to assign</param>
    /// <returns>No content on success</returns>
    /// <response code="204">Role assigned successfully</response>
    /// <response code="400">If validation fails (validation_failed), no role has this name (admin_role_not_found), the caller does not outrank the user (admin_hierarchy_insufficient), the role is at or above the caller's rank (admin_role_assign_above_rank), the user already has the role (admin_role_already_assigned), the role has a rank above 0 and the user has no verified email (admin_email_verification_required), or the assignment failed, also when the role changed concurrently (admin_role_assign_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions) or does not hold every permission the role grants (admin_role_assign_escalation)</response>
    /// <response code="404">If no user has this ID (admin_user_not_found)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpPost("users/{id:guid}/roles")]
    [RequirePermission(AppPermissions.PlatformUsers.AssignRoles)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> AssignRole(
        Guid id,
        [FromBody] AssignRoleRequest request,
        CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var result = await adminService.AssignRoleAsync(callerUserId, id, request.ToInput(), cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>
    /// Removes a role from a user.
    /// </summary>
    /// <remarks>
    /// The caller must outrank the target user and cannot remove roles at or above their own rank.
    /// </remarks>
    /// <param name="id">The user ID</param>
    /// <param name="role">The role name to remove</param>
    /// <returns>No content on success</returns>
    /// <response code="204">Role removed successfully</response>
    /// <response code="400">If no role has this name (admin_role_not_found), the user is the caller (admin_role_self_remove), the caller does not outrank the user (admin_hierarchy_insufficient), the role is at or above the caller's rank (admin_role_remove_above_rank), the user does not have the role (admin_role_not_assigned), removing it would leave no platform operator (admin_last_role_holder), or the removal failed (admin_role_remove_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If no user has this ID (admin_user_not_found)</response>
    /// <response code="409">Another account change is in progress. Try again (admin_account_change_busy).</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpDelete("users/{id:guid}/roles/{role:roleName}")]
    [RequirePermission(AppPermissions.PlatformUsers.AssignRoles)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> RemoveRole(Guid id, string role, CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var result = await adminService.RemoveRoleAsync(callerUserId, id, role, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>
    /// Assigns a role to a user by the role's stable ID.
    /// </summary>
    /// <remarks>
    /// Enforces the same rules as assigning by name: the caller must outrank the target user, can only
    /// assign roles below their own rank and must hold every permission the role grants. The role is
    /// matched by ID only, so renaming it never changes which role this request targets.
    /// </remarks>
    /// <param name="id">The user ID</param>
    /// <param name="roleId">The ID of the role to assign</param>
    /// <returns>No content on success</returns>
    /// <response code="204">Role assigned successfully</response>
    /// <response code="400">If the caller does not outrank the user (admin_hierarchy_insufficient), the role is at or above the caller's rank (admin_role_assign_above_rank), the user already has the role (admin_role_already_assigned), the role has a rank above 0 and the user has no verified email (admin_email_verification_required), or the assignment failed, also when the role changed concurrently (admin_role_assign_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions) or does not hold every permission the role grants (admin_role_assign_escalation)</response>
    /// <response code="404">If no user has this ID (admin_user_not_found) or no role has this ID (admin_role_not_found)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpPut("users/{id:guid}/role-assignments/{roleId:guid}")]
    [RequirePermission(AppPermissions.PlatformUsers.AssignRoles)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> AssignRoleById(Guid id, Guid roleId, CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var result = await adminService.AssignRoleByIdAsync(callerUserId, id, roleId, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>
    /// Removes a role from a user by the role's stable ID.
    /// </summary>
    /// <remarks>
    /// Enforces the same rules as removing by name: the caller must outrank the target user, cannot remove
    /// roles at or above their own rank or their own roles, and the last platform operator keeps the role.
    /// The role is matched by ID only, so renaming it never changes which role this request targets.
    /// </remarks>
    /// <param name="id">The user ID</param>
    /// <param name="roleId">The ID of the role to remove</param>
    /// <returns>No content on success</returns>
    /// <response code="204">Role removed successfully</response>
    /// <response code="400">If the user is the caller (admin_role_self_remove), the caller does not outrank the user (admin_hierarchy_insufficient), the role is at or above the caller's rank (admin_role_remove_above_rank), the user does not have the role (admin_role_not_assigned), removing it would leave no platform operator (admin_last_role_holder), or the removal failed (admin_role_remove_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If no user has this ID (admin_user_not_found) or no role has this ID (admin_role_not_found)</response>
    /// <response code="409">Another account change is in progress. Try again (admin_account_change_busy).</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpDelete("users/{id:guid}/role-assignments/{roleId:guid}")]
    [RequirePermission(AppPermissions.PlatformUsers.AssignRoles)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> RemoveRoleById(Guid id, Guid roleId, CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var result = await adminService.RemoveRoleByIdAsync(callerUserId, id, roleId, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>
    /// Locks a user account, preventing login.
    /// </summary>
    /// <remarks>
    /// The caller must outrank the target user and cannot lock themselves. The last eligible superuser cannot be locked.
    /// </remarks>
    /// <param name="id">The user ID</param>
    /// <returns>No content on success</returns>
    /// <response code="204">User locked successfully</response>
    /// <response code="400">If the user is the caller (admin_lock_self_action), the caller does not outrank the user (admin_hierarchy_insufficient), no eligible platform operator would remain (admin_last_platform_operator_cannot_lock), or the lock failed (admin_lock_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If no user has this ID (admin_user_not_found)</response>
    /// <response code="409">Another account change is in progress. Try again (admin_account_change_busy).</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpPost("users/{id:guid}/lock")]
    [RequirePermission(AppPermissions.PlatformUsers.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> LockUser(Guid id, CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var result = await adminService.LockUserAsync(callerUserId, id, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>
    /// Unlocks a user account, allowing login.
    /// </summary>
    /// <remarks>
    /// The caller needs platform.users.manage and must outrank the target user. Platform operators require separate recovery.
    /// </remarks>
    /// <param name="id">The user ID</param>
    /// <returns>No content on success</returns>
    /// <response code="204">User unlocked successfully</response>
    /// <response code="400">If the caller does not outrank the user (admin_hierarchy_insufficient), the target is a platform operator (admin_operator_unlock_requires_recovery), or the unlock failed (admin_unlock_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If no user has this ID (admin_user_not_found)</response>
    /// <response code="409">Another account change is in progress. Try again (admin_account_change_busy).</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpPost("users/{id:guid}/unlock")]
    [RequirePermission(AppPermissions.PlatformUsers.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> UnlockUser(Guid id, CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var result = await adminService.UnlockUserAsync(callerUserId, id, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>
    /// Permanently deletes a user account.
    /// </summary>
    /// <remarks>
    /// The caller must outrank the target user and cannot delete themselves or the last platform operator.
    /// Workspace owners must transfer ownership before deletion. Other memberships are removed with the account.
    /// </remarks>
    /// <param name="id">The user ID</param>
    /// <returns>No content on success</returns>
    /// <response code="204">User deleted successfully</response>
    /// <response code="400">If the user is the caller (admin_delete_self_action), the caller does not outrank the user (admin_hierarchy_insufficient), deleting the user would leave no platform operator (admin_last_superuser_cannot_delete), the user owns a workspace and ownership must be transferred first (admin_workspace_owner_cannot_delete), or the deletion failed (admin_delete_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If no user has this ID (admin_user_not_found)</response>
    /// <response code="409">Another account change is in progress. Try again (admin_account_change_busy).</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpDelete("users/{id:guid}")]
    [RequirePermission(AppPermissions.PlatformUsers.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> DeleteUser(Guid id, CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var result = await adminService.DeleteUserAsync(callerUserId, id, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>
    /// Manually verifies a user's email address.
    /// </summary>
    /// <remarks>
    /// The caller must outrank the target user.
    /// </remarks>
    /// <param name="id">The user ID</param>
    /// <returns>No content on success</returns>
    /// <response code="204">Email verified successfully</response>
    /// <response code="400">If the caller does not outrank the user (admin_hierarchy_insufficient), the email is already verified (auth_email_already_verified), or the verification failed (admin_email_verification_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If no user has this ID (admin_user_not_found)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpPost("users/{id:guid}/verify-email")]
    [RequirePermission(AppPermissions.PlatformUsers.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> VerifyEmail(Guid id, CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var result = await adminService.VerifyEmailAsync(callerUserId, id, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>
    /// Sends a password reset email to a user on behalf of an admin.
    /// </summary>
    /// <remarks>
    /// The caller must outrank the target user.
    /// </remarks>
    /// <param name="id">The user ID</param>
    /// <returns>No content on success</returns>
    /// <response code="204">Password reset email sent successfully</response>
    /// <response code="400">If the caller does not outrank the user (admin_hierarchy_insufficient)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If no user has this ID (admin_user_not_found)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpPost("users/{id:guid}/send-password-reset")]
    [RequirePermission(AppPermissions.PlatformUsers.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> SendPasswordReset(Guid id, CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var result = await adminService.SendPasswordResetAsync(callerUserId, id, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>
    /// Disables two-factor authentication for a user.
    /// </summary>
    /// <remarks>
    /// The caller must outrank the target user and cannot disable their own 2FA from the admin panel.
    /// </remarks>
    /// <param name="id">The user ID</param>
    /// <param name="request">Optional reason for disabling 2FA</param>
    /// <returns>No content on success</returns>
    /// <response code="204">2FA disabled successfully</response>
    /// <response code="400">If validation fails (validation_failed), the user is the caller (admin_disable_two_factor_self_action), the caller does not outrank the user (admin_hierarchy_insufficient), the user has no two-factor authentication enabled (admin_two_factor_not_enabled), or disabling it failed (admin_disable_two_factor_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If no user has this ID (admin_user_not_found)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpPost("users/{id:guid}/disable-2fa")]
    [RequirePermission(AppPermissions.PlatformUsers.ManageTwoFactor)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> DisableTwoFactor(
        Guid id,
        [FromBody] DisableTwoFactorRequest request,
        CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var result = await adminService.DisableTwoFactorAsync(callerUserId, id, request.Reason, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>
    /// Creates a new user account and sends an invitation email.
    /// </summary>
    /// <remarks>
    /// Creates a new user account and sends an invitation email with a password reset link.
    /// </remarks>
    /// <param name="request">The user creation request containing email and optional name fields</param>
    /// <returns>The created user's ID</returns>
    /// <response code="201">User created; the body carries the new user's ID and the Location header points at the GetUser endpoint, which needs platform.users.view</response>
    /// <response code="400">If validation fails (validation_failed), a user with this email already exists (admin_email_already_registered), or the account could not be created (admin_create_user_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpPost("users")]
    [RequirePermission(AppPermissions.PlatformUsers.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(typeof(CreatedResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult> CreateUser(
        [FromBody] CreateUserRequest request,
        CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var result = await adminService.CreateUserAsync(callerUserId, request.ToInput(), cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Created(Url.Action(nameof(GetUser), new { id = result.Value }), new CreatedResponse { Id = result.Value });
    }

    /// <summary>
    /// Gets all roles with their permissions and what the caller may do with each.
    /// </summary>
    /// <remarks>
    /// Gets all roles with user counts, scope, the permissions each role effectively grants and what the
    /// caller may do with each (<c>canManage</c>, <c>canEditDescription</c>, <c>heldByCaller</c>,
    /// <c>lockReason</c>, <c>missingPermissions</c>, the same values as the role detail). Ordered by rank,
    /// highest first, then by name (ordinal).
    /// </remarks>
    /// <returns>A list of roles with the number of users in each</returns>
    /// <response code="200">Returns the list of roles</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpGet("roles")]
    [RequirePermission(AppPermissions.PlatformRoles.View)]
    [ProducesResponseType(typeof(IReadOnlyList<AdminRoleResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<AdminRoleResponse>>> ListRoles(
        CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var roles = await adminService.GetRolesAsync(callerUserId, cancellationToken);

        return Ok(roles.Select(r => r.ToResponse()).ToList());
    }

    /// <summary>
    /// Gets the caller's own authority over roles.
    /// </summary>
    /// <remarks>
    /// Gets the caller's own authority over roles: their rank, the roles they hold at that rank, whether
    /// they hold platform.roles.manage, the ranks they may give a new role and the tenant rank ceiling. Not cached:
    /// it reflects role changes on the next request.
    /// </remarks>
    /// <returns>The caller's role authority</returns>
    /// <response code="200">Returns the caller's role authority</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpGet("roles/authority")]
    [RequirePermission(AppPermissions.PlatformRoles.View)]
    [ProducesResponseType(typeof(CallerRoleAuthorityResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<CallerRoleAuthorityResponse>> GetRoleAuthority(
        CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var authority = await roleManagementService.GetCallerAuthorityAsync(callerUserId, cancellationToken);

        return Ok(authority.ToResponse());
    }

    /// <summary>
    /// Gets a single role with its permissions and what the caller may do with it.
    /// </summary>
    /// <remarks>
    /// Gets detailed information about a single role, including its permissions, user count, whether the
    /// caller may manage it (<c>canManage</c>, <c>canEditDescription</c>) and why not (<c>lockReason</c>,
    /// <c>missingPermissions</c>), the ranks the caller may set (<c>rankRange</c>,
    /// <c>hasUnverifiedHolders</c>) and the permissions they may grant (<c>grantablePermissions</c>).
    /// </remarks>
    /// <param name="id">The role ID</param>
    /// <returns>The role details with permissions</returns>
    /// <response code="200">Returns the role details</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If no role has this ID (roles_role_not_found)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpGet("roles/{id:guid}")]
    [RequirePermission(AppPermissions.PlatformRoles.View)]
    [ProducesResponseType(typeof(RoleDetailResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RoleDetailResponse>> GetRole(Guid id, CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var result = await roleManagementService.GetRoleDetailAsync(id, callerUserId, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Ok(result.Value.ToResponse());
    }

    /// <summary>
    /// Lists the places the caller could move a role to.
    /// </summary>
    /// <remarks>
    /// Lists the places the caller could move a role to, highest first, relative to the other roles (Above
    /// the top level, SameAs and Below each level, NoAuthority last), each with <c>canPlace</c>, the first
    /// <c>lockReason</c>, <c>isCurrent</c> and how many other roles the move would shift to make room
    /// (<c>respacedRoleCount</c>). The move endpoint applies the same rule, so a place with <c>canPlace</c>
    /// true is accepted. Not cached. Empty for a platform role.
    /// </remarks>
    /// <param name="id">The role ID</param>
    /// <returns>The places the role could be moved to</returns>
    /// <response code="200">Returns the places</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If no role has this ID (roles_role_not_found)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpGet("roles/{id:guid}/placements")]
    [RequirePermission(AppPermissions.PlatformRoles.View)]
    [ProducesResponseType(typeof(RolePlacementsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RolePlacementsResponse>> GetRolePlacements(Guid id,
        CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var result = await roleManagementService.GetRolePlacementsAsync(id, callerUserId, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Ok(result.Value.ToResponse());
    }

    /// <summary>
    /// Moves a custom role relative to another role.
    /// </summary>
    /// <remarks>
    /// Moves a custom role relative to another role: onto the anchor's level (SameAs), onto a new level
    /// directly above or below it, or to rank 0 (NoAuthority). The server picks the rank and, when no rank
    /// is free there, shifts other roles the caller manages just enough to make room without changing their
    /// order. A place where the role already is changes nothing (200 with the current rank). The same rules
    /// as a rank update apply.
    /// </remarks>
    /// <param name="id">The role ID</param>
    /// <param name="request">The anchor role and the placement</param>
    /// <returns>The role's new rank and the roles shifted to make room</returns>
    /// <response code="200">Role moved (or already at the place)</response>
    /// <response code="400">If the request is invalid (validation_failed, also when the anchor is the moved role itself), the anchor is not another tenant role (roles_position_anchor_not_found), the role is a system role (roles_system_role_rank_cannot_be_changed), the role or the place is at or above the caller's rank (roles_rank_insufficient), the place is outside the tenant rank range (roles_rank_out_of_range, never reached while every stored tenant rank is valid), the move raises the role while a holder has no verified email (roles_rank_requires_verified_holders), there is no room at the place (roles_position_no_room), the roles kept changing while the role was being placed (roles_position_conflict: nothing was changed and the request can be retried), or the move was refused because it would reorder other roles (roles_update_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions) or does not hold every permission the role grants (roles_target_permissions_unheld)</response>
    /// <response code="404">If no role has this ID (roles_role_not_found)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpPut("roles/{id:guid}/position")]
    [RequirePermission(AppPermissions.PlatformRoles.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(typeof(RolePositionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RolePositionResponse>> SetRolePosition(
        Guid id,
        [FromBody] SetRolePositionRequest request,
        CancellationToken cancellationToken)
    {
        // The body validator cannot see the route id, so a role anchored to itself is refused here
        if (request.AnchorRoleId == id)
        {
            ModelState.AddModelError(nameof(SetRolePositionRequest.AnchorRoleId),
                "The anchor role must be another role than the one being moved.");
            return ValidationProblem(ModelState);
        }

        var callerUserId = userContext.AuthenticatedUserId;
        var result = await roleManagementService.SetRolePositionAsync(id, request.ToInput(), callerUserId,
            cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Ok(result.Value.ToResponse());
    }

    /// <summary>
    /// Creates a new custom role, optionally ranked.
    /// </summary>
    /// <remarks>
    /// A rank above 0 must be strictly below the caller's rank and below every platform role's rank.
    /// </remarks>
    /// <param name="request">The role name, optional description and optional rank</param>
    /// <returns>The created role's ID</returns>
    /// <response code="201">Role created; the body carries the new role's ID and the Location header points at the GetRole endpoint, which needs platform.roles.view</response>
    /// <response code="400">If validation fails (validation_failed), the name is reserved for a system role (roles_system_role_name_reserved) or taken (roles_role_name_taken), the rank is outside the tenant rank range (roles_rank_out_of_range) or not below the caller's rank (roles_rank_insufficient), or the role could not be created (roles_create_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpPost("roles")]
    [RequirePermission(AppPermissions.PlatformRoles.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(typeof(CreatedResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult> CreateRole(
        [FromBody] CreateRoleRequest request,
        CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var result = await roleManagementService.CreateRoleAsync(request.ToInput(), callerUserId, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Created(Url.Action(nameof(GetRole), new { id = result.Value }), new CreatedResponse { Id = result.Value });
    }

    /// <summary>
    /// Updates an existing role's name, description and/or rank.
    /// </summary>
    /// <remarks>
    /// System roles cannot be renamed or re-ranked. The caller must rank strictly above the role and hold
    /// every permission it grants, except for description-only edits of a role the caller holds; a new rank
    /// must also be strictly below the caller's rank and below every platform role's rank.
    /// </remarks>
    /// <param name="id">The role ID</param>
    /// <param name="request">The fields to update</param>
    /// <returns>No content on success</returns>
    /// <response code="204">Role updated successfully</response>
    /// <response code="400">If validation fails (validation_failed), a system role would be renamed (roles_system_role_cannot_be_renamed) or re-ranked (roles_system_role_rank_cannot_be_changed), the role or the new rank is at or above the caller's rank (roles_rank_insufficient), the new rank is outside the tenant rank range (roles_rank_out_of_range), the rank would be raised while a user holding the role has no verified email (roles_rank_requires_verified_holders), the new name is reserved for a system role (roles_system_role_name_reserved) or taken (roles_role_name_taken), or the update failed, also when the role changed concurrently (roles_update_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions) or does not hold every permission the role grants (roles_target_permissions_unheld)</response>
    /// <response code="404">If no role has this ID (roles_role_not_found)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpPut("roles/{id:guid}")]
    [RequirePermission(AppPermissions.PlatformRoles.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> UpdateRole(
        Guid id,
        [FromBody] UpdateRoleRequest request,
        CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var result = await roleManagementService.UpdateRoleAsync(id, request.ToInput(), callerUserId, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>
    /// Deletes a custom role.
    /// </summary>
    /// <remarks>
    /// System roles and roles with assigned users cannot be deleted. The caller must rank strictly above
    /// the role and hold every permission it grants.
    /// </remarks>
    /// <param name="id">The role ID</param>
    /// <returns>No content on success</returns>
    /// <response code="204">Role deleted successfully</response>
    /// <response code="400">If the role is a system role (roles_system_role_cannot_be_deleted), the role is at or above the caller's rank (roles_rank_insufficient), users are assigned to it (roles_role_has_users), or the deletion failed (roles_delete_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions) or does not hold every permission the role grants (roles_target_permissions_unheld)</response>
    /// <response code="404">If no role has this ID (roles_role_not_found)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpDelete("roles/{id:guid}")]
    [RequirePermission(AppPermissions.PlatformRoles.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> DeleteRole(Guid id, CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var result = await roleManagementService.DeleteRoleAsync(id, callerUserId, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>
    /// Replaces all permissions on a role.
    /// </summary>
    /// <remarks>
    /// Rotates security stamps for affected users. Superuser permissions cannot be modified, and platform
    /// permissions (the Platform permission groups) cannot be granted to a Tenant role. The caller must
    /// rank strictly above the role, hold every permission it currently grants, and hold every permission
    /// being granted.
    /// </remarks>
    /// <param name="id">The role ID</param>
    /// <param name="request">The new set of permissions</param>
    /// <returns>No content on success</returns>
    /// <response code="204">Permissions updated successfully</response>
    /// <response code="400">If validation fails (validation_failed), the role is a platform operator role, whose permissions are fixed (roles_superuser_permissions_fixed), the role is at or above the caller's rank (roles_rank_insufficient), a permission is unknown (roles_invalid_permission), a platform permission is requested for a Tenant role (roles_platform_permission_not_assignable), or the role's users kept changing while the permissions were saved (roles_permissions_update_conflict: nothing was changed and the request can be retried)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions), does not hold every permission the role currently grants (roles_target_permissions_unheld), or does not hold every requested permission (roles_cannot_grant_unheld_permission)</response>
    /// <response code="404">If no role has this ID (roles_role_not_found)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpPut("roles/{id:guid}/permissions")]
    [RequirePermission(AppPermissions.PlatformRoles.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> SetRolePermissions(
        Guid id,
        [FromBody] SetPermissionsRequest request,
        CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var result = await roleManagementService.SetRolePermissionsAsync(id, request.ToInput(), callerUserId, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>
    /// Returns all available permissions grouped by category.
    /// </summary>
    /// <remarks>
    /// Returns all available permissions grouped by category, with the scope of each category. Permissions
    /// of a Platform category can only be granted to a Platform role.
    /// </remarks>
    /// <returns>Permission groups</returns>
    /// <response code="200">Returns the permission groups</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpGet("permissions")]
    [RequirePermission(AppPermissions.PlatformRoles.View)]
    [ProducesResponseType(typeof(IReadOnlyList<PermissionGroupResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public ActionResult<IReadOnlyList<PermissionGroupResponse>> GetAllPermissions()
    {
        var permissions = roleManagementService.GetAllPermissions();
        return Ok(permissions.Select(p => p.ToResponse()).ToList());
    }

    /// <summary>
    /// Gets a paginated audit trail for a specific user.
    /// </summary>
    /// <remarks>
    /// Callers may read their own trail; for other users the caller must have a strictly higher role rank
    /// than the target. In another user's trail, <c>metadata</c> of <c>AdminDisableTwoFactor</c> events (the reason
    /// an admin typed) is null unless the caller holds <c>platform.users.view_pii</c>.
    /// </remarks>
    /// <param name="id">The user ID</param>
    /// <param name="request">Pagination parameters</param>
    /// <returns>A paginated list of audit events for the user</returns>
    /// <response code="200">Returns the audit events</response>
    /// <response code="400">If validation fails (validation_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions) or does not outrank the user, unless the user is the caller (admin_hierarchy_insufficient)</response>
    /// <response code="404">If no user has this ID (admin_user_not_found)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpGet("users/{id:guid}/audit")]
    [RequirePermission(AppPermissions.PlatformUsers.View)]
    [ProducesResponseType(typeof(ListAuditEventsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ListAuditEventsResponse>> GetUserAuditTrail(
        Guid id,
        [FromQuery] ListAuditEventsRequest request,
        CancellationToken cancellationToken)
    {
        var callerUserId = userContext.AuthenticatedUserId;
        var result = await adminService.GetUserAuditTrailAsync(callerUserId, id, request.PageNumber,
            request.PageSize, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        var response = result.Value.ToResponse();

        if (id != callerUserId && !userContext.HasPermission(AppPermissions.PlatformUsers.ViewPii))
        {
            response = response.WithMaskedPii();
        }

        return Ok(response);
    }
}
