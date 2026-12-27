using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Tenancy;
using MyProject.Shared;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Workspaces;

/// <summary>
/// The holder's own support grant. Giving up access needs only a current session of the holding account, so it stays
/// possible after the account loses platform operator authority.
/// </summary>
[Route("api/v1/account/workspace-support")]
[Tags("WorkspaceSupport")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AccountWorkspaceSupportController(IWorkspaceSupportGrants support) : ApiController
{
    /// <summary>Ends the signed-in account's own support grant.</summary>
    /// <remarks>
    /// Works from any current session of the holding account and needs no recent sign-in or operator authority.
    /// Another account's grant reads as missing. An already expired grant is recorded as expired.
    /// </remarks>
    /// <param name="grantId">The caller's grant. No workspace selector or body is accepted.</param>
    /// <response code="204">Grant ended.</response>
    /// <response code="400">Unexpected body or workspace selector (bad_request).</response>
    /// <response code="401">The session is missing or invalid (auth_not_authenticated).</response>
    /// <response code="404">No open grant of this account (not_found).</response>
    /// <response code="409">Another change is in progress (workspace_change_busy).</response>
    [HttpPost("{grantId:guid}/exit")]
    [RequestScope(RequestScopeKind.Account)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ExitWorkspaceSupport(Guid grantId, CancellationToken cancellationToken)
    {
        if (await WorkspaceRoute.HasUnexpectedInputAsync(Request, cancellationToken))
        {
            return BadRequest();
        }

        return (await support.ExitAsync(grantId, cancellationToken)).Outcome switch
        {
            SupportGrantOutcome.Success => NoContent(),
            SupportGrantOutcome.Unauthenticated => ProblemFactory.Create(ErrorMessages.Auth.NotAuthenticated, ErrorType.Unauthorized),
            SupportGrantOutcome.Busy => ProblemFactory.Create(ErrorMessages.Workspace.ChangeBusy, ErrorType.Conflict),
            _ => NotFound()
        };
    }
}
