using Microsoft.AspNetCore.Mvc;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Tenancy;
using MyProject.WebApi.Features.Workspaces.Dtos;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Workspaces;

/// <summary>Workspace navigation for the current global account.</summary>
[Route("api/v1/account/workspaces")]
[Tags("Workspaces")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WorkspaceDirectoryController(IWorkspaceDirectory directory) : ApiController
{
    /// <summary>Lists this account's workspace destinations.</summary>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>Identifiers and names only, with no grants or membership information about other users.</returns>
    /// <response code="200">Current destinations for this account.</response>
    /// <response code="401">The session is missing or invalid (auth_not_authenticated).</response>
    [HttpGet]
    [RequestScope(RequestScopeKind.Account)]
    [ProducesResponseType(typeof(WorkspaceDestinationResponse[]), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<WorkspaceDestinationResponse[]>> ListMyWorkspaces(CancellationToken cancellationToken)
    {
        var results = await directory.ListMineAsync(cancellationToken);
        return Ok(results.Select(w => new WorkspaceDestinationResponse(w.TenantId, w.Name)).ToArray());
    }
}
