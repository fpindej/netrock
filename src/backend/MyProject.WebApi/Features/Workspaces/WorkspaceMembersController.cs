using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Identity;
using MyProject.Application.Tenancy;
using MyProject.Application.Tenancy.Members;
using MyProject.Infrastructure.Tenancy;
using MyProject.Shared;
using MyProject.WebApi.Features.Workspaces.Dtos.Members;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Workspaces;

/// <summary>Local controls for ordinary memberships in one workspace.</summary>
[Route("api/v1/t/{tenantId:workspaceId}/members")]
[Tags("WorkspaceMembers")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ProducesResponseType(StatusCodes.Status400BadRequest)]
[ProducesResponseType(StatusCodes.Status401Unauthorized)]
[ProducesResponseType(StatusCodes.Status403Forbidden)]
[ProducesResponseType(StatusCodes.Status404NotFound)]
public sealed class WorkspaceMembersController(IWorkspaceMembers members, IWorkspaceAccess access, IUserContext user) : ApiController
{
    /// <summary>Lists members and their local role assignments.</summary>
    /// <response code="200">A stable page of memberships.</response>
    /// <response code="400">Invalid pagination or selector (bad_request, validation_failed).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Ownership or active member delegation is required (auth_insufficient_permissions).</response>
    /// <response code="404">Workspace unavailable (not_found).</response>
    [HttpGet]
    [RequestScope(RequestScopeKind.Workspace)]
    [ProducesResponseType(typeof(WorkspaceMembersResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListWorkspaceMembers(Guid tenantId, [FromQuery] ListWorkspaceMembersRequest request,
        CancellationToken cancellationToken)
    {
        if (user.UserId is not { } account || access.ForMember(tenantId, account) is not { } member)
        {
            return NotFound();
        }
        var result = await members.ListAsync(tenantId, member.MembershipId, request.PageNumber, request.PageSize, cancellationToken);
        return result.Outcome == WorkspaceMemberOutcome.Success
            ? Ok(new WorkspaceMembersResponse(tenantId, member.MembershipId, result.TotalCount, result.PageNumber,
                result.PageSize, result.Members.Select(m => new WorkspaceMemberResponse(m.MembershipId, m.Email, m.IsOwner,
                    m.IsSuspended, m.RoleIds, m.CanManage, m.CanGrantRoles, m.LockReason)).ToArray()))
            : FromOutcome(result.Outcome);
    }

    /// <summary>Replaces one member's workspace roles.</summary>
    /// <response code="204">The member has exactly the requested roles.</response>
    /// <response code="400">Invalid request or member verification required for new roles (bad_request, validation_failed, workspace_member_verification_required).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Member or role outside delegated authority (auth_insufficient_permissions, workspace_level_protected, workspace_grants_protected, workspace_delegation_protected).</response>
    /// <response code="404">Workspace or member unavailable (not_found).</response>
    /// <response code="409">Concurrent change (workspace_member_changed, workspace_change_busy).</response>
    [HttpPut("{membershipId:guid}/roles")]
    [RequestScope(RequestScopeKind.Workspace)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SetMemberRoles(Guid tenantId, Guid membershipId, [FromBody] SetMemberRolesRequest request,
        CancellationToken cancellationToken) =>
        request.Expected is null ? BadRequest() : FromOutcome(await members.SetRolesAsync(tenantId, request.ExpectedMembershipId,
            membershipId, request.Expected.ToState(), request.RoleIds, cancellationToken));

    /// <summary>Suspends or restores access to this workspace only.</summary>
    /// <response code="204">The requested suspension state is in effect.</response>
    /// <response code="400">Invalid request (bad_request, validation_failed).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Member or role outside delegated authority (auth_insufficient_permissions, workspace_level_protected, workspace_grants_protected, workspace_delegation_protected).</response>
    /// <response code="404">Workspace or member unavailable (not_found).</response>
    /// <response code="409">Concurrent change (workspace_member_changed, workspace_change_busy).</response>
    [HttpPut("{membershipId:guid}/suspension")]
    [RequestScope(RequestScopeKind.Workspace)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SetMemberSuspension(Guid tenantId, Guid membershipId,
        [FromBody] SetMemberSuspensionRequest request, CancellationToken cancellationToken)
    {
        if (request.Expected is null)
        {
            return BadRequest();
        }
        var state = request.Expected.ToState();
        return FromOutcome(request.Suspended
            ? await members.SuspendAsync(tenantId, request.ExpectedMembershipId, membershipId, state, cancellationToken)
            : await members.ResumeAsync(tenantId, request.ExpectedMembershipId, membershipId, state, cancellationToken));
    }

    /// <summary>Removes a membership without deleting the account.</summary>
    /// <response code="204">Membership and local assignments removed.</response>
    /// <response code="400">Invalid request (bad_request, validation_failed).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Only an owner can remove ordinary members (auth_insufficient_permissions).</response>
    /// <response code="404">Workspace or member unavailable (not_found).</response>
    /// <response code="409">Concurrent change (workspace_member_changed, workspace_change_busy).</response>
    [HttpPost("{membershipId:guid}/remove")]
    [RequestScope(RequestScopeKind.Workspace)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RemoveWorkspaceMember(Guid tenantId, Guid membershipId,
        [FromBody] RemoveWorkspaceMemberRequest request, CancellationToken cancellationToken) =>
        request.Expected is null ? BadRequest() : FromOutcome(await members.RemoveAsync(tenantId, request.ExpectedMembershipId,
            membershipId, request.Expected.ToState(), cancellationToken));

    private IActionResult FromOutcome(WorkspaceMemberOutcome outcome) => outcome switch
    {
        WorkspaceMemberOutcome.Success => NoContent(),
        WorkspaceMemberOutcome.Missing or WorkspaceMemberOutcome.NotFound => NotFound(),
        WorkspaceMemberOutcome.Forbidden or WorkspaceMemberOutcome.Protected =>
            ProblemFactory.Create(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden),
        WorkspaceMemberOutcome.LevelProtected => ProblemFactory.Create(ErrorMessages.Workspace.LevelProtected, ErrorType.Forbidden),
        WorkspaceMemberOutcome.GrantsProtected => ProblemFactory.Create(ErrorMessages.Workspace.GrantsProtected, ErrorType.Forbidden),
        WorkspaceMemberOutcome.DelegationProtected => ProblemFactory.Create(ErrorMessages.Workspace.DelegationProtected, ErrorType.Forbidden),
        WorkspaceMemberOutcome.Invalid => BadRequest(),
        WorkspaceMemberOutcome.VerificationRequired =>
            ProblemFactory.Create(ErrorMessages.Workspace.MemberVerificationRequired, ErrorType.Validation),
        WorkspaceMemberOutcome.Busy => ProblemFactory.Create(ErrorMessages.Workspace.ChangeBusy, ErrorType.Conflict),
        WorkspaceMemberOutcome.Stale => ProblemFactory.Create(ErrorMessages.Workspace.MemberChanged, ErrorType.Conflict),
        _ => throw new InvalidOperationException("Unknown workspace member outcome.")
    };
}
