using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Tenancy.Invitations;
using MyProject.Infrastructure.Tenancy;
using MyProject.Shared;
using MyProject.WebApi.Features.Workspaces.Dtos.Invitations;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Workspaces;

/// <summary>The signed-in recipient's workspace invitations. Acceptance derives the workspace from the invitation.</summary>
[Route("api/v1/account/workspaces/invitations")]
[Tags("WorkspaceInbox")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ProducesResponseType(StatusCodes.Status400BadRequest)]
[ProducesResponseType(StatusCodes.Status401Unauthorized)]
public sealed class WorkspaceInboxController(IWorkspaceInvitations invitations) : ApiController
{
    /// <summary>Lists invitations addressed to this verified account.</summary>
    /// <response code="200">Unexpired invitations.</response>
    /// <response code="400">Unexpected workspace selector (bad_request).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    [HttpGet]
    [RequestScope(RequestScopeKind.Account)]
    [ProducesResponseType(typeof(ReceivedWorkspaceInvitationResponse[]), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListMyWorkspaceInvitations(CancellationToken cancellationToken)
    {
        if (WorkspaceRoute.HasCompetingSelector(Request))
        {
            return BadRequest();
        }
        var results = await invitations.ListMineAsync(cancellationToken);
        return Ok(results.Select(i => new ReceivedWorkspaceInvitationResponse(i.Id, i.TenantId, i.WorkspaceName,
            i.RoleId, i.RoleName, i.ExpiresAt)).ToArray());
    }

    /// <summary>Accepts one addressed invitation with the reviewed workspace and role.</summary>
    /// <response code="204">The membership was created.</response>
    /// <response code="400">Invalid consent or conflicting selector (bad_request, validation_failed).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="404">The invitation is unavailable or has changed (not_found).</response>
    /// <response code="409">Concurrent change (workspace_change_busy).</response>
    [HttpPost("{invitationId:guid}/accept")]
    [RequestScope(RequestScopeKind.Account)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> AcceptWorkspaceInvitation(Guid invitationId, [FromBody] AcceptWorkspaceInvitationRequest request,
        CancellationToken cancellationToken)
    {
        if (WorkspaceRoute.HasCompetingSelector(Request))
        {
            return BadRequest();
        }
        var consent = new WorkspaceInvitationConsent(request.ExpectedWorkspaceId, request.ExpectedRoleId);
        return await invitations.AcceptAsync(invitationId, consent, cancellationToken) switch
        {
            WorkspaceInvitationOutcome.Success => NoContent(),
            WorkspaceInvitationOutcome.Busy => ProblemFactory.Create(ErrorMessages.Workspace.ChangeBusy, ErrorType.Conflict),
            _ => NotFound()
        };
    }
}
