using Microsoft.AspNetCore.Mvc;
using MyProject.Application.Identity;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Tenancy;
using MyProject.WebApi.Features.Workspaces.Dtos;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Workspaces;

/// <summary>Authenticated workspace navigation.</summary>
[Route("api/v1/t/{tenantId:workspaceId}/authority")]
[Tags("Workspaces")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WorkspaceAccessController(IWorkspaceAccess access, IUserContext user) : ApiController
{
    /// <summary>Gets the signed-in member's current access to this workspace.</summary>
    /// <remarks>Does not switch the session. Other tabs can select other workspaces independently.</remarks>
    /// <param name="tenantId">Canonical lowercase workspace UUID from the route.</param>
    /// <returns>Display context for this membership only.</returns>
    /// <response code="200">The current workspace and effective grants.</response>
    /// <response code="400">Another workspace selector was supplied (bad_request).</response>
    /// <response code="401">The session is missing or invalid (auth_not_authenticated).</response>
    /// <response code="404">No active membership is available at this address (not_found).</response>
    [HttpGet]
    [RequestScope(RequestScopeKind.Workspace)]
    [ProducesResponseType(typeof(WorkspaceAccessResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<WorkspaceAccessResponse> GetWorkspaceAccess([FromRoute] Guid tenantId) =>
        user.UserId is { } accountId && access.ForMember(tenantId, accountId) is { } membership
            ? Ok(new WorkspaceAccessResponse
            {
                TenantId = membership.TenantId,
                Name = membership.Name,
                MembershipId = membership.MembershipId,
                IsOwner = membership.IsOwner,
                CanManageMembers = membership.CanManageMembers,
                Permissions = membership.Permissions
            })
            : NotFound();
}
