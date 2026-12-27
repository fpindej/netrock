using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Tenancy;
using MyProject.Shared;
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

    /// <summary>Lists pending ownership offers for the signed-in account.</summary>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>Addressed offers only. An offer does not admit the nominee to the workspace.</returns>
    /// <response code="200">Unexpired offers for this verified account, earliest deadline first.</response>
    /// <response code="401">The session is missing or invalid (auth_not_authenticated).</response>
    [HttpGet("owner-offers")]
    [RequestScope(RequestScopeKind.Account)]
    [ProducesResponseType(typeof(OwnershipOfferResponse[]), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<OwnershipOfferResponse[]>> ListMyOwnerOffers(CancellationToken cancellationToken)
    {
        var results = await directory.ListOwnerOffersAsync(cancellationToken);
        return Ok(results.Select(o => new OwnershipOfferResponse(o.Id, o.TenantId, o.Name, o.IsRecovery, o.ExpiresAt, o.IsTransfer)).ToArray());
    }

    /// <summary>Accepts one ownership nomination for the signed-in account.</summary>
    /// <param name="offerId">The inbox offer ID. No workspace selector or body is accepted.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <response code="204">Ownership accepted. An existing workspace suspension remains in force.</response>
    /// <response code="400">Unexpected body or workspace selector (bad_request).</response>
    /// <response code="401">The session is missing or invalid (auth_not_authenticated).</response>
    /// <response code="404">No eligible nomination (not_found).</response>
    /// <response code="409">Another change is in progress (workspace_change_busy).</response>
    [HttpPost("owner-offers/{offerId:guid}/accept")]
    [RequestScope(RequestScopeKind.Account)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> AcceptOwnerOffer(Guid offerId, CancellationToken cancellationToken)
    {
        if (WorkspaceRoute.HasCompetingSelector(Request)
            || (HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true
                && await Request.Body.ReadAsync(new byte[1], cancellationToken) != 0))
        {
            return BadRequest();
        }

        return await directory.AcceptAsync(offerId, cancellationToken) switch
        {
            WorkspaceWriteOutcome.Success => NoContent(),
            WorkspaceWriteOutcome.Busy => ProblemFactory.Create(ErrorMessages.Workspace.ChangeBusy, ErrorType.Conflict),
            _ => NotFound()
        };
    }
}
