using Microsoft.AspNetCore.Mvc;
using MyProject.Application.Identity;
using MyProject.Application.Tenancy;
using MyProject.Application.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy;
using MyProject.Shared;
using MyProject.WebApi.Features.Workspaces.Dtos.Audit;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Workspaces;

/// <summary>Owner read access to the receipts of one workspace.</summary>
[Route("api/v1/t/{tenantId:workspaceId}/audit")]
[Tags("WorkspaceAudit")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ProducesResponseType(StatusCodes.Status400BadRequest)]
[ProducesResponseType(StatusCodes.Status401Unauthorized)]
[ProducesResponseType(StatusCodes.Status403Forbidden)]
[ProducesResponseType(StatusCodes.Status404NotFound)]
public sealed class WorkspaceAuditController(IWorkspaceAuditLog auditLog, IWorkspaceAccess access, IUserContext user) : ApiController
{
    /// <summary>Lists the workspace's audit receipts, newest first.</summary>
    /// <remarks>
    /// Only an approved owner, through the membership named by expectedMembershipId, can read. Receipts of this
    /// workspace only, never the platform audit log or account details. Ordered by occurredAt descending with a fixed
    /// tiebreak. membershipId narrows to receipts performed by that membership or recorded against it, including
    /// memberships that were since removed. Never cached.
    /// </remarks>
    /// <response code="200">A stable page of receipts.</response>
    /// <response code="400">Invalid pagination or membership selector (bad_request, validation_failed).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Workspace ownership through the expected membership is required (auth_insufficient_permissions).</response>
    /// <response code="404">Workspace unavailable (not_found).</response>
    [HttpGet]
    [RequestScope(RequestScopeKind.Workspace)]
    [ProducesResponseType(typeof(WorkspaceAuditResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListWorkspaceAuditEvents(Guid tenantId, [FromQuery] ListWorkspaceAuditRequest request,
        CancellationToken cancellationToken)
    {
        if (user.UserId is not { } account || access.ForMember(tenantId, account) is not { } member)
        {
            return NotFound();
        }
        if (request.ExpectedMembershipId is not { } expected)
        {
            return BadRequest();
        }

        var result = await auditLog.ListAsync(tenantId, expected, request.MembershipId, request.PageNumber,
            request.PageSize, cancellationToken);
        return result.Outcome switch
        {
            WorkspaceAuditOutcome.Success => Ok(new WorkspaceAuditResponse(tenantId, member.MembershipId, result.TotalCount,
                result.PageNumber, result.PageSize, result.Items.Select(e => new WorkspaceAuditEventResponse(e.Action,
                    e.OccurredAt, e.ActorMembershipId, e.TargetType, e.TargetId)).ToArray())),
            WorkspaceAuditOutcome.Missing => NotFound(),
            WorkspaceAuditOutcome.Forbidden => ProblemFactory.Create(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden),
            WorkspaceAuditOutcome.Invalid => BadRequest(),
            _ => throw new InvalidOperationException("Unknown workspace audit outcome.")
        };
    }
}
