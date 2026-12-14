using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Features.Admin;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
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
    /// Gets a paginated list of all users, optionally filtered by a search term.
    /// </summary>
    /// <param name="request">Pagination and search parameters</param>
    /// <returns>A paginated list of users with admin-level details</returns>
    /// <response code="200">Returns the paginated user list</response>
    /// <response code="400">If the pagination parameters are invalid</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission</response>
    [HttpGet("users")]
    [RequirePermission(AppPermissions.Users.View)]
    [ProducesResponseType(typeof(ListUsersResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<ListUsersResponse>> ListUsers(
        [FromQuery] ListUsersRequest request,
        CancellationToken cancellationToken)
    {
        var canViewPii = userContext.HasPermission(AppPermissions.Users.ViewPii);

        var result = await adminService.GetUsersAsync(
            request.PageNumber, request.PageSize, canViewPii, request.Search, cancellationToken);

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
    /// <response code="403">If the user does not have the required permission</response>
    /// <response code="404">If the user was not found</response>
    [HttpGet("users/{id:guid}")]
    [RequirePermission(AppPermissions.Users.View)]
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

        if (id != userContext.AuthenticatedUserId && !userContext.HasPermission(AppPermissions.Users.ViewPii))
        {
            response = response.WithMaskedPii();
        }

        return Ok(response);
    }

    /// <summary>
    /// Gets what the caller may do with a user's roles and account: how their ranks compare
    /// (<c>relation</c>), the roles the user holds with whether the caller may remove each
    /// (<c>currentRoles</c>), the roles the caller may assign with why not (<c>assignableRoles</c>, only
    /// for callers holding users.assign_roles) and the account flags (<c>canManage</c>,
    /// <c>canAssignRoles</c>, <c>canManageTwoFactor</c>, <c>canViewAuditTrail</c>). Computed by the same
    /// rules the user endpoints enforce. Roles are ordered by rank, highest first, then by name
    /// (ordinal). Not cached: it reflects role changes on the next request.
    /// </summary>
    /// <param name="id">The user ID</param>
    /// <returns>The caller's authority over the user's roles</returns>
    /// <response code="200">Returns the role assignment</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission</response>
    /// <response code="404">If the user was not found</response>
    [HttpGet("users/{id:guid}/role-assignment")]
    [RequirePermission(AppPermissions.Users.View)]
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
    /// Assigns a role to a user. The caller must outrank the target user
    /// and can only assign roles below their own rank.
    /// </summary>
    /// <param name="id">The user ID</param>
    /// <param name="request">The role to assign</param>
    /// <returns>No content on success</returns>
    /// <response code="204">Role assigned successfully</response>
    /// <response code="400">If the role is invalid, the user already has it, or hierarchy check fails</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission</response>
    /// <response code="404">If the user was not found</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPost("users/{id:guid}/roles")]
    [RequirePermission(AppPermissions.Users.AssignRoles)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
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
    /// Removes a role from a user. The caller must outrank the target user
    /// and cannot remove roles at or above their own rank.
    /// </summary>
    /// <param name="id">The user ID</param>
    /// <param name="role">The role name to remove</param>
    /// <returns>No content on success</returns>
    /// <response code="204">Role removed successfully</response>
    /// <response code="400">If the role is invalid, the user doesn't have it, or hierarchy check fails</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission</response>
    /// <response code="404">If the user was not found</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpDelete("users/{id:guid}/roles/{role:roleName}")]
    [RequirePermission(AppPermissions.Users.AssignRoles)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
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
    /// Locks a user account, preventing login. The caller must outrank the target user
    /// and cannot lock themselves.
    /// </summary>
    /// <param name="id">The user ID</param>
    /// <returns>No content on success</returns>
    /// <response code="204">User locked successfully</response>
    /// <response code="400">If the lock operation failed or hierarchy check fails</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission</response>
    /// <response code="404">If the user was not found</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPost("users/{id:guid}/lock")]
    [RequirePermission(AppPermissions.Users.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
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
    /// Unlocks a user account, allowing login. The caller must outrank the target user.
    /// </summary>
    /// <param name="id">The user ID</param>
    /// <returns>No content on success</returns>
    /// <response code="204">User unlocked successfully</response>
    /// <response code="400">If the unlock operation failed or hierarchy check fails</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission</response>
    /// <response code="404">If the user was not found</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPost("users/{id:guid}/unlock")]
    [RequirePermission(AppPermissions.Users.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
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
    /// Permanently deletes a user account. The caller must outrank the target user
    /// and cannot delete themselves or the last user with an administrative role.
    /// </summary>
    /// <param name="id">The user ID</param>
    /// <returns>No content on success</returns>
    /// <response code="204">User deleted successfully</response>
    /// <response code="400">If the delete operation failed or hierarchy check fails</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission</response>
    /// <response code="404">If the user was not found</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpDelete("users/{id:guid}")]
    [RequirePermission(AppPermissions.Users.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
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
    /// Manually verifies a user's email address. The caller must outrank the target user.
    /// </summary>
    /// <param name="id">The user ID</param>
    /// <returns>No content on success</returns>
    /// <response code="204">Email verified successfully</response>
    /// <response code="400">If the email is already verified or hierarchy check fails</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission</response>
    /// <response code="404">If the user was not found</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPost("users/{id:guid}/verify-email")]
    [RequirePermission(AppPermissions.Users.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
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
    /// The caller must outrank the target user.
    /// </summary>
    /// <param name="id">The user ID</param>
    /// <returns>No content on success</returns>
    /// <response code="204">Password reset email sent successfully</response>
    /// <response code="400">If the hierarchy check fails</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission</response>
    /// <response code="404">If the user was not found</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPost("users/{id:guid}/send-password-reset")]
    [RequirePermission(AppPermissions.Users.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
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
    /// Disables two-factor authentication for a user. The caller must outrank the target user
    /// and cannot disable their own 2FA from the admin panel.
    /// </summary>
    /// <param name="id">The user ID</param>
    /// <param name="request">Optional reason for disabling 2FA</param>
    /// <returns>No content on success</returns>
    /// <response code="204">2FA disabled successfully</response>
    /// <response code="400">If the operation failed, 2FA is not enabled, or hierarchy check fails</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission</response>
    /// <response code="404">If the user was not found</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPost("users/{id:guid}/disable-2fa")]
    [RequirePermission(AppPermissions.Users.ManageTwoFactor)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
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
    /// Creates a new user account and sends an invitation email with a password reset link.
    /// </summary>
    /// <param name="request">The user creation request containing email and optional name fields</param>
    /// <returns>The created user's ID</returns>
    /// <response code="201">User created; the body carries the new user's ID and the Location header points at the GetUser endpoint, which needs users.view</response>
    /// <response code="400">If the email is already taken or validation fails</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPost("users")]
    [RequirePermission(AppPermissions.Users.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(typeof(CreatedResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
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
    /// Gets all roles with user counts, scope, the permissions each role effectively grants and what
    /// the caller may do with each (<c>canManage</c>, <c>canEditDescription</c>, <c>heldByCaller</c>,
    /// <c>lockReason</c>, <c>missingPermissions</c>, the same values as the role detail). Ordered by
    /// rank, highest first, then by name (ordinal).
    /// </summary>
    /// <returns>A list of roles with the number of users in each</returns>
    /// <response code="200">Returns the list of roles</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission</response>
    [HttpGet("roles")]
    [RequirePermission(AppPermissions.Roles.View)]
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
    /// Gets the caller's own authority over roles: their rank, the roles they hold at that rank,
    /// whether they hold roles.manage, the ranks they may give a new role and the tenant rank ceiling.
    /// Not cached: it reflects role changes on the next request.
    /// </summary>
    /// <returns>The caller's role authority</returns>
    /// <response code="200">Returns the caller's role authority</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission</response>
    [HttpGet("roles/authority")]
    [RequirePermission(AppPermissions.Roles.View)]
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
    /// Gets detailed information about a single role, including its permissions, user count, whether
    /// the caller may manage it (<c>canManage</c>, <c>canEditDescription</c>) and why not
    /// (<c>lockReason</c>, <c>missingPermissions</c>), the ranks the caller may set
    /// (<c>rankRange</c>, <c>hasUnverifiedHolders</c>) and the permissions they may grant
    /// (<c>grantablePermissions</c>).
    /// </summary>
    /// <param name="id">The role ID</param>
    /// <returns>The role details with permissions</returns>
    /// <response code="200">Returns the role details</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission</response>
    /// <response code="404">If the role was not found</response>
    [HttpGet("roles/{id:guid}")]
    [RequirePermission(AppPermissions.Roles.View)]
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
    /// Lists the places the caller could move a role to, highest first, relative to the other roles
    /// (Above the top level, SameAs and Below each level, NoAuthority last), each with
    /// <c>canPlace</c>, the first <c>lockReason</c>, <c>isCurrent</c> and how many other roles the move
    /// would shift to make room (<c>respacedRoleCount</c>). The move endpoint applies the same rule, so
    /// a place with <c>canPlace</c> true is accepted. Not cached. Empty for a platform role.
    /// </summary>
    /// <param name="id">The role ID</param>
    /// <returns>The places the role could be moved to</returns>
    /// <response code="200">Returns the places</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission</response>
    /// <response code="404">If the role was not found</response>
    [HttpGet("roles/{id:guid}/placements")]
    [RequirePermission(AppPermissions.Roles.View)]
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
    /// Moves a custom role relative to another role: onto the anchor's level (SameAs), onto a new
    /// level directly above or below it, or to rank 0 (NoAuthority). The server picks the rank and,
    /// when no rank is free there, shifts other roles the caller manages just enough to make room
    /// without changing their order. A place where the role already is changes nothing (200 with the
    /// current rank). The same rules as a rank update apply.
    /// </summary>
    /// <param name="id">The role ID</param>
    /// <param name="request">The anchor role and the placement</param>
    /// <returns>The role's new rank and the roles shifted to make room</returns>
    /// <response code="200">Role moved (or already at the place)</response>
    /// <response code="400">If the request is invalid (validation_failed, also when the anchor is the moved role itself), the anchor is not another tenant role (roles_position_anchor_not_found), the role is a system role, the role or the place is at or above the caller's rank, the place is outside the tenant rank range (roles_rank_out_of_range, never reached while every stored tenant rank is valid), the move raises the role while a holder has no verified email, there is no room at the place (roles_position_no_room), or the roles kept changing while the role was being placed (roles_position_conflict: nothing was changed and the request can be retried)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission or does not hold every permission the role grants</response>
    /// <response code="404">If the role was not found</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPut("roles/{id:guid}/position")]
    [RequirePermission(AppPermissions.Roles.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(typeof(RolePositionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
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
    /// Creates a new custom role, optionally ranked. A rank above 0 must be strictly below the
    /// caller's rank and below every platform role's rank.
    /// </summary>
    /// <param name="request">The role name, optional description and optional rank</param>
    /// <returns>The created role's ID</returns>
    /// <response code="201">Role created; the body carries the new role's ID and the Location header points at the GetRole endpoint, which needs roles.view</response>
    /// <response code="400">If the role name is taken, the rank is not allowed, or validation fails</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPost("roles")]
    [RequirePermission(AppPermissions.Roles.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(typeof(CreatedResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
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
    /// Updates an existing role's name, description and/or rank. System roles cannot be renamed or
    /// re-ranked. The caller must rank strictly above the role and hold every permission it grants,
    /// except for description-only edits of a role the caller holds; a new rank must also be
    /// strictly below the caller's rank and below every platform role's rank.
    /// </summary>
    /// <param name="id">The role ID</param>
    /// <param name="request">The fields to update</param>
    /// <returns>No content on success</returns>
    /// <response code="204">Role updated successfully</response>
    /// <response code="400">If the update is invalid (system role rename or re-rank, name taken, role or new rank at or above the caller's rank, rank out of range, a raised rank while a user holding the role has no verified email, etc.)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission or does not hold every permission the role grants</response>
    /// <response code="404">If the role was not found</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPut("roles/{id:guid}")]
    [RequirePermission(AppPermissions.Roles.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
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
    /// Deletes a custom role. System roles and roles with assigned users cannot be deleted.
    /// The caller must rank strictly above the role and hold every permission it grants.
    /// </summary>
    /// <param name="id">The role ID</param>
    /// <returns>No content on success</returns>
    /// <response code="204">Role deleted successfully</response>
    /// <response code="400">If the role is a system role, has users assigned, or is at or above the caller's rank</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission or does not hold every permission the role grants</response>
    /// <response code="404">If the role was not found</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpDelete("roles/{id:guid}")]
    [RequirePermission(AppPermissions.Roles.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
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
    /// Replaces all permissions on a role. Rotates security stamps for affected users.
    /// Superuser permissions cannot be modified, and platform permissions (the Platform permission
    /// groups) cannot be granted to a Tenant role. The caller must rank strictly above the role,
    /// hold every permission it currently grants, and hold every permission being granted.
    /// </summary>
    /// <param name="id">The role ID</param>
    /// <param name="request">The new set of permissions</param>
    /// <returns>No content on success</returns>
    /// <response code="204">Permissions updated successfully</response>
    /// <response code="400">If the permissions are invalid, a platform permission is requested for a Tenant role, Superuser is targeted, the role is at or above the caller's rank, or the role's users kept changing while the permissions were saved (nothing was changed and the request can be retried)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission, or does not hold the role's current or requested permissions</response>
    /// <response code="404">If the role was not found</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPut("roles/{id:guid}/permissions")]
    [RequirePermission(AppPermissions.Roles.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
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
    /// Returns all available permissions grouped by category, with the scope of each category.
    /// Permissions of a Platform category can only be granted to a Platform role.
    /// </summary>
    /// <returns>Permission groups</returns>
    /// <response code="200">Returns the permission groups</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission</response>
    [HttpGet("permissions")]
    [RequirePermission(AppPermissions.Roles.View)]
    [ProducesResponseType(typeof(IReadOnlyList<PermissionGroupResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public ActionResult<IReadOnlyList<PermissionGroupResponse>> GetAllPermissions()
    {
        var permissions = roleManagementService.GetAllPermissions();
        return Ok(permissions.Select(p => p.ToResponse()).ToList());
    }

    /// <summary>
    /// Gets a paginated audit trail for a specific user. Callers may read their own trail; for
    /// other users the caller must have a strictly higher role rank than the target.
    /// </summary>
    /// <param name="id">The user ID</param>
    /// <param name="request">Pagination parameters</param>
    /// <returns>A paginated list of audit events for the user</returns>
    /// <response code="200">Returns the audit events</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission or does not outrank the target user</response>
    /// <response code="404">If the user was not found</response>
    [HttpGet("users/{id:guid}/audit")]
    [RequirePermission(AppPermissions.Users.View)]
    [ProducesResponseType(typeof(ListAuditEventsResponse), StatusCodes.Status200OK)]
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

        return Ok(result.Value.ToResponse());
    }
}
