using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Tenancy;
using MyProject.Shared;
using MyProject.WebApi.Authorization;
using MyProject.WebApi.Features.Admin.Dtos.Workspaces;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Admin;

/// <summary>Platform operations on the directory. The target ID never sets the request's workspace authority.</summary>
[Route("api/v1/admin/workspaces")]
[Tags("WorkspaceProvisioning")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequirePermission(AppPermissions.Workspaces.Manage)]
[ProducesResponseType(StatusCodes.Status400BadRequest)]
[ProducesResponseType(StatusCodes.Status401Unauthorized)]
[ProducesResponseType(StatusCodes.Status403Forbidden)]
[ProducesResponseType(StatusCodes.Status404NotFound)]
public sealed class WorkspaceProvisioningController(IWorkspaceProvisioning provisioning) : ApiController
{
    /// <summary>Lists workspace names, states and outstanding offer IDs.</summary>
    /// <response code="200">Operational metadata in stable name and ID order.</response>
    /// <response code="400">Invalid pagination or conflicting selector (bad_request, validation_failed).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">An eligible platform operator is required (auth_insufficient_permissions).</response>
    /// <response code="404">The directory is unavailable (not_found).</response>
    [HttpGet]
    [RequestScope(RequestScopeKind.Platform)]
    [ProducesResponseType(typeof(WorkspaceCatalogResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListWorkspaces([FromQuery] ListWorkspacesRequest request, CancellationToken cancellationToken)
    {
        if (WorkspaceRoute.HasCompetingSelector(Request) || request.PageNumber < 1 || request.PageSize is < 1 or > 100)
        {
            return BadRequest();
        }

        var (outcome, page) = await provisioning.ListAsync(request.PageNumber, request.PageSize, cancellationToken);
        return page is null ? Failure(outcome) : Ok(new WorkspaceCatalogResponse(page.Multiple, page.TotalCount,
            page.Items.Select(w => new WorkspaceEntryResponse(w.Id, w.Name, w.Status, w.OfferId, w.OfferExpiresAt)).ToArray()));
    }

    /// <summary>Creates a pending workspace with an offer for a verified first owner.</summary>
    /// <response code="201">Awaiting the nominee's acceptance.</response>
    /// <response code="400">Invalid request or nominee (bad_request, validation_failed, workspace_nominee_ineligible).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">An eligible operator with a recent sign-in is required (auth_insufficient_permissions, workspace_sign_in_required).</response>
    /// <response code="404">Additional workspaces are disabled (not_found).</response>
    /// <response code="409">Concurrent change (workspace_change_busy).</response>
    [HttpPost]
    [RequestScope(RequestScopeKind.Platform)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(typeof(OwnerOfferReceiptResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateWorkspace([FromBody] CreateWorkspaceRequest request, CancellationToken cancellationToken)
    {
        if (WorkspaceRoute.HasCompetingSelector(Request) || !WorkspaceName.IsValid(request.Name))
        {
            return BadRequest();
        }
        var result = await provisioning.CreatePendingWorkspaceAsync(request.Name, request.NomineeUserId, cancellationToken);
        return Receipt(result);
    }

    /// <summary>Nominates a first or replacement owner.</summary>
    /// <response code="201">A new offer is awaiting acceptance.</response>
    /// <response code="400">Invalid request or nominee (bad_request, validation_failed, workspace_nominee_ineligible).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">An eligible operator with a recent sign-in is required (auth_insufficient_permissions, workspace_sign_in_required).</response>
    /// <response code="404">Workspace unavailable (not_found).</response>
    /// <response code="409">Stale offer, existing owner or concurrent change (workspace_offer_changed, workspace_change_busy).</response>
    [HttpPost("{id:workspaceId}/owner-offers")]
    [RequestScope(RequestScopeKind.Platform)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(typeof(OwnerOfferReceiptResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> IssueOwnerOffer(Guid id, [FromBody] IssueOwnerOfferRequest request, CancellationToken cancellationToken)
    {
        if (WorkspaceRoute.HasCompetingSelector(Request) || request.ExpectedOfferId == Guid.Empty)
        {
            return BadRequest();
        }
        var expected = request.ExpectedOfferId is { } offerId ? ExpectedOwnerOffer.Exactly(offerId) : ExpectedOwnerOffer.None;
        return Receipt(await provisioning.IssueOwnerOfferAsync(id, request.NomineeUserId, expected, cancellationToken));
    }

    /// <summary>Withdraws an exact offer without activating or deleting the workspace.</summary>
    /// <response code="204">Offer withdrawn.</response>
    /// <response code="400">Invalid request (bad_request, validation_failed).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">An eligible operator with a recent sign-in is required (auth_insufficient_permissions, workspace_sign_in_required).</response>
    /// <response code="404">Workspace unavailable (not_found).</response>
    /// <response code="409">Stale offer or concurrent change (workspace_offer_changed, workspace_change_busy).</response>
    [HttpPost("{id:workspaceId}/owner-offers/cancel")]
    [RequestScope(RequestScopeKind.Platform)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CancelOwnerOffer(Guid id, [FromBody] CancelOwnerOfferRequest request, CancellationToken cancellationToken)
    {
        if (WorkspaceRoute.HasCompetingSelector(Request) || request.ExpectedOfferId == Guid.Empty)
        {
            return BadRequest();
        }
        var result = await provisioning.CancelOwnerOfferAsync(id, request.ExpectedOfferId, cancellationToken);
        return result.Outcome == OwnerOfferOutcome.Success ? NoContent() : Failure(result.Outcome);
    }

    /// <summary>Suspends an active workspace without changing its members or offers.</summary>
    /// <remarks>
    /// Closes the workspace to every member, including owners, until it is resumed. Memberships, roles, ownership and
    /// owner offers stay unchanged, and the operator gains no access. Repeating the request conflicts.
    /// </remarks>
    /// <response code="204">Workspace suspended.</response>
    /// <response code="400">Unexpected body or selector (bad_request).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">An eligible operator with a recent sign-in is required (auth_insufficient_permissions, workspace_sign_in_required).</response>
    /// <response code="404">Workspace unavailable (not_found).</response>
    /// <response code="409">Workspace not active or concurrent change (workspace_offer_changed, workspace_change_busy).</response>
    [HttpPost("{id:workspaceId}/suspend")]
    [RequestScope(RequestScopeKind.Platform)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SuspendWorkspace(Guid id, CancellationToken cancellationToken)
    {
        if (await WorkspaceRoute.HasUnexpectedInputAsync(Request, cancellationToken))
        {
            return BadRequest();
        }
        var result = await provisioning.SuspendWorkspaceAsync(id, cancellationToken);
        return result.Outcome == OwnerOfferOutcome.Success ? NoContent() : Failure(result.Outcome);
    }

    /// <summary>Lifts the suspension of a workspace without changing its members or offers.</summary>
    /// <remarks>
    /// Only a suspended workspace can be resumed. A pending workspace stays pending, and a workspace without a
    /// recoverable owner stays closed to every member until its ownership is recovered. Repeating the request
    /// conflicts.
    /// </remarks>
    /// <response code="204">Workspace resumed.</response>
    /// <response code="400">Unexpected body or selector (bad_request).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">An eligible operator with a recent sign-in is required (auth_insufficient_permissions, workspace_sign_in_required).</response>
    /// <response code="404">Workspace unavailable (not_found).</response>
    /// <response code="409">Workspace not suspended or concurrent change (workspace_offer_changed, workspace_change_busy).</response>
    [HttpPost("{id:workspaceId}/resume")]
    [RequestScope(RequestScopeKind.Platform)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ResumeWorkspace(Guid id, CancellationToken cancellationToken)
    {
        if (await WorkspaceRoute.HasUnexpectedInputAsync(Request, cancellationToken))
        {
            return BadRequest();
        }
        var result = await provisioning.ResumeWorkspaceAsync(id, cancellationToken);
        return result.Outcome == OwnerOfferOutcome.Success ? NoContent() : Failure(result.Outcome);
    }

    private IActionResult Receipt(OwnerOfferResult result) =>
        result is { Outcome: OwnerOfferOutcome.Success, TenantId: { } id, OfferId: { } offer }
            ? StatusCode(StatusCodes.Status201Created, new OwnerOfferReceiptResponse(id, offer))
            : Failure(result.Outcome);

    private IActionResult Failure(OwnerOfferOutcome outcome) => outcome switch
    {
        OwnerOfferOutcome.Unavailable or OwnerOfferOutcome.Missing => NotFound(),
        OwnerOfferOutcome.Unauthenticated => ProblemFactory.Create(ErrorMessages.Auth.NotAuthenticated, ErrorType.Unauthorized),
        OwnerOfferOutcome.Forbidden => ProblemFactory.Create(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden),
        OwnerOfferOutcome.ReauthenticationRequired => ProblemFactory.Create(ErrorMessages.Workspace.SignInRequired, ErrorType.Forbidden),
        OwnerOfferOutcome.NomineeIneligible => ProblemFactory.Create(ErrorMessages.Workspace.NomineeIneligible, ErrorType.Validation),
        OwnerOfferOutcome.Conflict => ProblemFactory.Create(ErrorMessages.Workspace.OfferChanged, ErrorType.Conflict),
        OwnerOfferOutcome.Busy => ProblemFactory.Create(ErrorMessages.Workspace.ChangeBusy, ErrorType.Conflict),
        _ => throw new InvalidOperationException("Invalid owner offer result.")
    };
}
