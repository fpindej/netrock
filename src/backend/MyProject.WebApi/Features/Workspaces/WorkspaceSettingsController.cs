using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Tenancy;
using MyProject.Shared;
using MyProject.WebApi.Features.Workspaces.Dtos.RenameWorkspace;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Workspaces;

/// <summary>Owner controls for the selected workspace.</summary>
[Route("api/v1/t/{tenantId:workspaceId}")]
[Tags("Workspaces")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WorkspaceSettingsController(IWorkspaceSettings settings) : ApiController
{
    /// <summary>Renames the current workspace.</summary>
    /// <param name="tenantId">Canonical lowercase workspace UUID from the route.</param>
    /// <param name="request">Display name and the membership that opened the form.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>No content after saving.</returns>
    /// <response code="204">The workspace was renamed.</response>
    /// <response code="400">Invalid input or conflicting selector (validation_failed, bad_request).</response>
    /// <response code="401">The session is missing or invalid (auth_not_authenticated).</response>
    /// <response code="403">The original owner membership is required (auth_insufficient_permissions).</response>
    /// <response code="404">No active membership at this address (not_found).</response>
    /// <response code="409">Another change is in progress. Try again (workspace_change_busy).</response>
    [HttpPut("name")]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [RequestScope(RequestScopeKind.Workspace)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RenameWorkspace([FromRoute] Guid tenantId, [FromBody] RenameWorkspaceRequest request,
        CancellationToken cancellationToken) =>
        await settings.RenameAsync(tenantId, request.ExpectedMembershipId, request.Name, cancellationToken) switch
        {
            WorkspaceWriteOutcome.Success => NoContent(),
            WorkspaceWriteOutcome.Missing => NotFound(),
            WorkspaceWriteOutcome.Forbidden => ProblemFactory.Create(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden),
            WorkspaceWriteOutcome.Busy => ProblemFactory.Create(ErrorMessages.Workspace.ChangeBusy, ErrorType.Conflict),
            _ => throw new InvalidOperationException("Unknown workspace write outcome.")
        };
}
