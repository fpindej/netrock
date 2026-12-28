using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Identity;
using MyProject.Application.Tenancy;
using MyProject.Application.Tenancy.Roles;
using MyProject.Infrastructure.Tenancy;
using MyProject.Shared;
using MyProject.WebApi.Features.Admin;
using MyProject.WebApi.Features.Workspaces.Dtos.WorkspaceRoles;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Workspaces;

/// <summary>Owner management of roles in the selected workspace.</summary>
[Route("api/v1/t/{tenantId:workspaceId}/roles")]
[Tags("WorkspaceRoles")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ProducesResponseType(StatusCodes.Status400BadRequest)]
[ProducesResponseType(StatusCodes.Status401Unauthorized)]
[ProducesResponseType(StatusCodes.Status403Forbidden)]
[ProducesResponseType(StatusCodes.Status404NotFound)]
public sealed class WorkspaceRolesController(IWorkspaceRoles roles, IWorkspaceAccess access, IUserContext user) : ApiController
{
    /// <summary>Lists this workspace's roles and the permissions an owner can grant.</summary>
    /// <response code="200">The current membership, roles and grantable permissions. Readers get no grantable permissions.</response>
    /// <response code="400">Conflicting selector (bad_request).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Ownership, active member delegation or a local roles.view grant is required (auth_insufficient_permissions).</response>
    /// <response code="404">Workspace unavailable (not_found).</response>
    [HttpGet]
    [RequestScope(RequestScopeKind.Workspace)]
    [ProducesResponseType(typeof(WorkspaceRolesResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListWorkspaceRoles(Guid tenantId, CancellationToken cancellationToken)
    {
        if (user.UserId is not { } account || access.ForMember(tenantId, account) is not { } member)
        {
            return NotFound();
        }

        var result = await roles.ListAsync(tenantId, member.MembershipId, cancellationToken);
        return result.Outcome == WorkspaceRoleOutcome.Success
            ? Ok(new WorkspaceRolesResponse(member.MembershipId, member.IsOwner, result.Roles.Select(r =>
                new WorkspaceRoleResponse(r.Id, r.Name, r.Rank, r.Permissions, r.HolderCount, r.AssignmentLock)).ToArray(),
                result.GrantablePermissions, result.Revision))
            : FromOutcome(result.Outcome);
    }

    /// <summary>Lists places for a role in this workspace.</summary>
    /// <response code="200">Relative places and the displayed revision.</response>
    /// <response code="400">Conflicting selector (bad_request).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Ownership is required (auth_insufficient_permissions).</response>
    /// <response code="404">Workspace or role unavailable (not_found).</response>
    [HttpGet("{roleId:guid}/placements")]
    [RequestScope(RequestScopeKind.Workspace)]
    [ProducesResponseType(typeof(WorkspaceRolePlacementsResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListWorkspaceRolePlacements(Guid tenantId, Guid roleId, CancellationToken cancellationToken)
    {
        if (user.UserId is not { } account || access.ForMember(tenantId, account) is not { } member)
        {
            return NotFound();
        }
        var result = await roles.PlacementsAsync(tenantId, member.MembershipId, roleId, cancellationToken);
        return result.Outcome == WorkspaceRoleOutcome.Success
            ? Ok(new WorkspaceRolePlacementsResponse(result.Revision, result.Options.Select(o => o.ToResponse()).ToArray()))
            : FromOutcome(result.Outcome);
    }

    /// <summary>Moves a workspace role to a relative level.</summary>
    /// <response code="204">Placement saved.</response>
    /// <response code="400">Invalid place or unverified holders (bad_request, validation_failed, workspace_invalid_role, roles_position_no_room, roles_rank_requires_verified_holders).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Ownership is required (auth_insufficient_permissions).</response>
    /// <response code="404">Workspace, role or anchor unavailable (not_found).</response>
    /// <response code="409">Concurrent change (workspace_role_changed, workspace_change_busy).</response>
    [HttpPut("{roleId:guid}/position")]
    [RequestScope(RequestScopeKind.Workspace)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SetWorkspaceRolePosition(Guid tenantId, Guid roleId,
        [FromBody] PositionWorkspaceRoleRequest request, CancellationToken cancellationToken) =>
        FromOutcome(await roles.PositionAsync(tenantId, request.ExpectedMembershipId, roleId, request.ExpectedRevision,
            request.AnchorRoleId, request.Placement, cancellationToken));

    /// <summary>Creates an unassigned role in this workspace.</summary>
    /// <response code="201">The new role ID.</response>
    /// <response code="400">Invalid role or request (workspace_invalid_role, bad_request, validation_failed).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Ownership is required (auth_insufficient_permissions).</response>
    /// <response code="404">Workspace unavailable (not_found).</response>
    /// <response code="409">Name taken or concurrent write (roles_role_name_taken, workspace_change_busy).</response>
    [HttpPost]
    [RequestScope(RequestScopeKind.Workspace)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(typeof(WorkspaceRoleCreatedResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateWorkspaceRole(Guid tenantId, [FromBody] CreateWorkspaceRoleRequest request,
        CancellationToken cancellationToken)
    {
        var result = await roles.CreateAsync(tenantId, request.ExpectedMembershipId, request.Name, request.Permissions, cancellationToken);
        return result.RoleId is { } id ? Created((string?)null, new WorkspaceRoleCreatedResponse(id)) : FromOutcome(result.Outcome);
    }

    /// <summary>Renames the selected workspace role.</summary>
    /// <response code="204">Change saved.</response>
    /// <response code="400">Invalid role or request (workspace_invalid_role, bad_request, validation_failed).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Ownership is required (auth_insufficient_permissions).</response>
    /// <response code="404">Workspace or role unavailable (not_found).</response>
    /// <response code="409">Change conflicts with current state (roles_role_name_taken, workspace_role_changed, workspace_change_busy).</response>
    [HttpPut("{roleId:guid}/name")]
    [RequestScope(RequestScopeKind.Workspace)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RenameWorkspaceRole(Guid tenantId, Guid roleId,
        [FromBody] RenameWorkspaceRoleRequest request, CancellationToken cancellationToken) =>
        request.Expected is null
            ? FromOutcome(WorkspaceRoleOutcome.Invalid)
            : FromOutcome(await roles.RenameAsync(tenantId, request.ExpectedMembershipId, roleId,
                request.Expected.ToState(), request.Name, cancellationToken));

    /// <summary>Replaces all explicit permissions on this role.</summary>
    /// <response code="204">Change saved.</response>
    /// <response code="400">Invalid role or request (workspace_invalid_role, bad_request, validation_failed).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Ownership is required (auth_insufficient_permissions).</response>
    /// <response code="404">Workspace or role unavailable (not_found).</response>
    /// <response code="409">Change conflicts with current state (workspace_role_changed, workspace_change_busy).</response>
    [HttpPut("{roleId:guid}/permissions")]
    [RequestScope(RequestScopeKind.Workspace)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SetWorkspaceRolePermissions(Guid tenantId, Guid roleId,
        [FromBody] SetWorkspaceGrantsRequest request, CancellationToken cancellationToken) =>
        request.Expected is null
            ? FromOutcome(WorkspaceRoleOutcome.Invalid)
            : FromOutcome(await roles.SetPermissionsAsync(tenantId, request.ExpectedMembershipId, roleId,
                request.Expected.ToState(), request.Permissions, cancellationToken));

    /// <summary>Deletes an unchanged, unassigned role.</summary>
    /// <response code="204">Change saved.</response>
    /// <response code="400">Invalid role or request (workspace_invalid_role, bad_request, validation_failed).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Ownership is required (auth_insufficient_permissions).</response>
    /// <response code="404">Workspace or role unavailable (not_found).</response>
    /// <response code="409">Change conflicts with current state (roles_role_has_users, workspace_role_changed, workspace_change_busy).</response>
    // Use a command route so intermediaries preserve the required concurrency precondition.
    [HttpPost("{roleId:guid}/delete")]
    [RequestScope(RequestScopeKind.Workspace)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteWorkspaceRole(Guid tenantId, Guid roleId,
        [FromBody] DeleteWorkspaceRoleRequest request, CancellationToken cancellationToken) =>
        request.Expected is null
            ? FromOutcome(WorkspaceRoleOutcome.Invalid)
            : FromOutcome(await roles.DeleteAsync(tenantId, request.ExpectedMembershipId, roleId,
                request.Expected.ToState(), cancellationToken));

    private IActionResult FromOutcome(WorkspaceRoleOutcome outcome) => outcome switch
    {
        WorkspaceRoleOutcome.Success => NoContent(),
        WorkspaceRoleOutcome.Missing or WorkspaceRoleOutcome.NotFound => NotFound(),
        WorkspaceRoleOutcome.Forbidden => ProblemFactory.Create(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden),
        WorkspaceRoleOutcome.HoldersNotVerified => ProblemFactory.Create(ErrorMessages.Roles.RankRequiresVerifiedHolders, ErrorType.Validation),
        WorkspaceRoleOutcome.NoRoom => ProblemFactory.Create(ErrorMessages.Roles.PositionNoRoom, ErrorType.Validation),
        WorkspaceRoleOutcome.Invalid => ProblemFactory.Create(ErrorMessages.Workspace.InvalidRole, ErrorType.Validation),
        WorkspaceRoleOutcome.Busy => ProblemFactory.Create(ErrorMessages.Workspace.ChangeBusy, ErrorType.Conflict),
        WorkspaceRoleOutcome.Stale => ProblemFactory.Create(ErrorMessages.Workspace.RoleChanged, ErrorType.Conflict),
        WorkspaceRoleOutcome.NameTaken => ProblemFactory.Create(ErrorMessages.Roles.RoleNameTaken, ErrorType.Conflict),
        WorkspaceRoleOutcome.Assigned => ProblemFactory.Create(ErrorMessages.Roles.RoleHasUsers, ErrorType.Conflict),
        _ => throw new InvalidOperationException("Unknown workspace role outcome.")
    };
}
