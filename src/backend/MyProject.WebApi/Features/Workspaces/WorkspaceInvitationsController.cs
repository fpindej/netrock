using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Identity;
using MyProject.Application.Tenancy;
using MyProject.Application.Tenancy.Invitations;
using MyProject.Infrastructure.Tenancy;
using MyProject.Shared;
using MyProject.WebApi.Features.Workspaces.Dtos.Invitations;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Workspaces;

/// <summary>Workspace-local invitations. Never create an account or grant access before consent.</summary>
[Route("api/v1/t/{tenantId:workspaceId}/invitations")]
[Tags("WorkspaceInvitations")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ProducesResponseType(StatusCodes.Status400BadRequest)]
[ProducesResponseType(StatusCodes.Status401Unauthorized)]
[ProducesResponseType(StatusCodes.Status403Forbidden)]
[ProducesResponseType(StatusCodes.Status404NotFound)]
public sealed class WorkspaceInvitationsController(IWorkspaceInvitations invitations, IWorkspaceAccess access, IUserContext user) : ApiController
{
    /// <summary>Lists pending invitations for a workspace owner.</summary>
    /// <response code="200">Unexpired invitations in order of expiry.</response>
    /// <response code="400">Ambiguous selector (bad_request).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Only an owner can list invitations (auth_insufficient_permissions).</response>
    /// <response code="404">No active membership (not_found).</response>
    [HttpGet]
    [RequestScope(RequestScopeKind.Workspace)]
    [ProducesResponseType(typeof(WorkspaceInvitationsResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListWorkspaceInvitations(Guid tenantId, CancellationToken cancellationToken)
    {
        if (user.UserId is not { } account || access.ForMember(tenantId, account) is not { } member)
        {
            return NotFound();
        }
        var result = await invitations.ListAsync(tenantId, member.MembershipId, cancellationToken);
        return result.Outcome == WorkspaceInvitationOutcome.Success
            ? Ok(new WorkspaceInvitationsResponse(tenantId, member.MembershipId, result.Invitations
                .Select(i => new PendingWorkspaceInvitationResponse(i.Id, i.NormalizedEmail, i.RoleId, i.RoleName, i.ExpiresAt)).ToArray()))
            : Failure(result.Outcome);
    }

    /// <summary>Records a 72-hour invitation without disclosing account existence.</summary>
    /// <response code="201">An invitation was recorded. No membership has been created.</response>
    /// <response code="400">Invalid address, role or request (bad_request, validation_failed).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Only the reviewing owner can invite (auth_insufficient_permissions).</response>
    /// <response code="404">No active membership (not_found).</response>
    /// <response code="409">Invitation pending or concurrent change (workspace_invitation_pending, workspace_change_busy, workspace_role_changed).</response>
    [HttpPost]
    [RequestScope(RequestScopeKind.Workspace)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(typeof(WorkspaceInvitationIssuedResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> InviteWorkspaceMember(Guid tenantId, [FromBody] InviteWorkspaceMemberRequest request,
        CancellationToken cancellationToken)
    {
        var result = await invitations.IssueAsync(tenantId, request.ExpectedMembershipId, request.Email, request.RoleId, request.RoleRevision, cancellationToken);
        return result is { Outcome: WorkspaceInvitationOutcome.Success, InvitationId: { } id }
            ? StatusCode(StatusCodes.Status201Created, new WorkspaceInvitationIssuedResponse(id))
            : Failure(result.Outcome);
    }

    /// <summary>Withdraws one invitation by ID.</summary>
    /// <response code="204">Invitation withdrawn.</response>
    /// <response code="400">Invalid request (bad_request, validation_failed).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Only the reviewing owner can withdraw (auth_insufficient_permissions).</response>
    /// <response code="404">Workspace or invitation unavailable (not_found).</response>
    /// <response code="409">Concurrent change (workspace_change_busy).</response>
    [HttpPost("{invitationId:guid}/revoke")]
    [RequestScope(RequestScopeKind.Workspace)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RevokeWorkspaceInvitation(Guid tenantId, Guid invitationId,
        [FromBody] RevokeWorkspaceInvitationRequest request, CancellationToken cancellationToken)
    {
        var outcome = await invitations.RevokeAsync(tenantId, request.ExpectedMembershipId, invitationId, cancellationToken);
        return outcome == WorkspaceInvitationOutcome.Success ? NoContent() : Failure(outcome);
    }

    private IActionResult Failure(WorkspaceInvitationOutcome outcome) => outcome switch
    {
        WorkspaceInvitationOutcome.Missing or WorkspaceInvitationOutcome.NotFound => NotFound(),
        WorkspaceInvitationOutcome.Forbidden => ProblemFactory.Create(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden),
        WorkspaceInvitationOutcome.Invalid => BadRequest(),
        WorkspaceInvitationOutcome.Busy => ProblemFactory.Create(ErrorMessages.Workspace.ChangeBusy, ErrorType.Conflict),
        WorkspaceInvitationOutcome.Stale => ProblemFactory.Create(ErrorMessages.Workspace.RoleChanged, ErrorType.Conflict),
        WorkspaceInvitationOutcome.Duplicate => ProblemFactory.Create(ErrorMessages.Workspace.InvitationPending, ErrorType.Conflict),
        _ => throw new InvalidOperationException("Unknown invitation outcome.")
    };
}
