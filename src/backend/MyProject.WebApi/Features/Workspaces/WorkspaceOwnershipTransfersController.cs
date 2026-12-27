using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Identity;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Tenancy;
using MyProject.Shared;
using MyProject.WebApi.Features.Workspaces.Dtos;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Workspaces;

/// <summary>An owner may offer their own ownership. Only the addressed recipient can accept it.</summary>
[Route("api/v1/t/{tenantId:workspaceId}/ownership-transfers")]
[Tags("WorkspaceOwnershipTransfers")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ProducesResponseType(StatusCodes.Status400BadRequest)]
[ProducesResponseType(StatusCodes.Status401Unauthorized)]
[ProducesResponseType(StatusCodes.Status403Forbidden)]
[ProducesResponseType(StatusCodes.Status404NotFound)]
public sealed class WorkspaceOwnershipTransfersController(IWorkspaceOwnershipTransfer transfers, IWorkspaceAccess access,
    IUserContext user) : ApiController
{
    /// <summary>Reviews the current ownership transfer as a workspace owner.</summary>
    /// <response code="200">Current offer and available actions, or no offer.</response>
    /// <response code="400">Ambiguous selector (bad_request).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Only an owner can review transfers (auth_insufficient_permissions).</response>
    /// <response code="404">No active membership (not_found).</response>
    [HttpGet]
    [RequestScope(RequestScopeKind.Workspace)]
    [ProducesResponseType(typeof(OwnershipTransferResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> ReviewOwnershipTransfer(Guid tenantId, CancellationToken cancellationToken)
    {
        if (user.UserId is not { } account || access.ForMember(tenantId, account) is not { } member)
        {
            return NotFound();
        }
        var result = await transfers.ReadAsync(tenantId, member.MembershipId, cancellationToken);
        if (result.Outcome != OwnershipTransferOutcome.Success)
        {
            return Failure(result.Outcome);
        }
        var pending = result.Transfer is { } transfer
            ? new PendingTransferResponse(transfer.Id, transfer.RecipientMembershipId, transfer.ExpiresAt,
                transfer.CanWithdraw, transfer.CanReplace)
            : null;
        return Ok(new OwnershipTransferResponse(tenantId, member.MembershipId, pending));
    }

    /// <summary>Offers ownership to a verified member for 72 hours.</summary>
    /// <response code="201">Transfer recorded. The recipient must accept.</response>
    /// <response code="400">Invalid request or recipient (bad_request, validation_failed).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">A recently signed-in owner is required (auth_insufficient_permissions, workspace_sign_in_required).</response>
    /// <response code="404">No active membership (not_found).</response>
    /// <response code="409">Offer changed or concurrent change (workspace_offer_changed, workspace_change_busy).</response>
    [HttpPost]
    [RequestScope(RequestScopeKind.Workspace)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(typeof(OwnershipTransferReceiptResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> OfferOwnershipTransfer(Guid tenantId, [FromBody] OfferOwnershipTransferRequest request,
        CancellationToken cancellationToken)
    {
        if (request.ExpectedOfferId == Guid.Empty)
        {
            return BadRequest();
        }
        var expected = request.ExpectedOfferId is { } id ? ExpectedOwnerOffer.Exactly(id) : ExpectedOwnerOffer.None;
        var result = await transfers.OfferAsync(tenantId, request.ExpectedMembershipId, request.RecipientMembershipId,
            expected, cancellationToken);
        return result.Outcome == OwnershipTransferOutcome.Success
            ? StatusCode(StatusCodes.Status201Created, new OwnershipTransferReceiptResponse(result.OfferId ?? throw new InvalidOperationException("Missing transfer receipt.")))
            : Failure(result.Outcome);
    }

    /// <summary>Withdraws an exact offer made by the current owner.</summary>
    /// <response code="204">Offer withdrawn.</response>
    /// <response code="400">Invalid request (bad_request, validation_failed).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Only an owner can withdraw (auth_insufficient_permissions).</response>
    /// <response code="404">No active membership (not_found).</response>
    /// <response code="409">Offer changed or concurrent change (workspace_offer_changed, workspace_change_busy).</response>
    [HttpPost("{offerId:guid}/withdraw")]
    [RequestScope(RequestScopeKind.Workspace)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> WithdrawOwnershipTransfer(Guid tenantId, Guid offerId,
        [FromBody] WithdrawOwnershipTransferRequest request, CancellationToken cancellationToken)
    {
        var result = await transfers.WithdrawAsync(tenantId, request.ExpectedMembershipId, offerId, cancellationToken);
        return result.Outcome == OwnershipTransferOutcome.Success ? NoContent() : Failure(result.Outcome);
    }

    private IActionResult Failure(OwnershipTransferOutcome outcome) => outcome switch
    {
        OwnershipTransferOutcome.Missing => NotFound(),
        OwnershipTransferOutcome.Forbidden => ProblemFactory.Create(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden),
        OwnershipTransferOutcome.ReauthenticationRequired => ProblemFactory.Create(ErrorMessages.Workspace.SignInRequired, ErrorType.Forbidden),
        OwnershipTransferOutcome.RecipientIneligible => BadRequest(),
        OwnershipTransferOutcome.Busy => ProblemFactory.Create(ErrorMessages.Workspace.ChangeBusy, ErrorType.Conflict),
        OwnershipTransferOutcome.Conflict => ProblemFactory.Create(ErrorMessages.Workspace.OfferChanged, ErrorType.Conflict),
        _ => throw new InvalidOperationException("Unknown ownership transfer outcome.")
    };
}
