using Microsoft.AspNetCore.Mvc;
using MyProject.Application.Features.Audit;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Tenancy;
using MyProject.WebApi.Authorization;
using MyProject.WebApi.Features.Audit.Dtos.ListAuditEvents;
using MyProject.WebApi.Features.Audit.Dtos.SearchAuditEvents;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Audit;

/// <summary>
/// Administrative endpoints for reading the audit log across all users. Platform scope: a single user's
/// trail stays under <c>api/v1/admin/users/{id}/audit</c> with its per-user rank check.
/// </summary>
[Route("api/v1/admin/audit")]
[Tags("Audit")]
public class AuditController(
    IAuditService auditService,
    IUserContext userContext) : ApiController
{
    /// <summary>
    /// Searches the audit log across all users with optional filters.
    /// </summary>
    /// <remarks>
    /// Set filters combine with AND; <c>from</c> and <c>to</c> are inclusive. Events are ordered by most recent
    /// first, ties broken by event id, so pages are stable. The <c>metadata</c> of <c>AdminDisableTwoFactor</c>
    /// events (the reason an admin typed) is null unless the caller holds <c>platform.users.view_pii</c>.
    /// </remarks>
    /// <param name="request">Filters and pagination</param>
    /// <returns>A paginated list of audit events</returns>
    /// <response code="200">Returns the matching audit events</response>
    /// <response code="400">If validation fails (validation_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpGet]
    [RequirePermission(AppPermissions.Audit.View)]
    [ProducesResponseType(typeof(ListAuditEventsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<ListAuditEventsResponse>> SearchAuditEvents(
        [FromQuery] SearchAuditEventsRequest request,
        CancellationToken cancellationToken)
    {
        var output = await auditService.ListAuditEventsAsync(request.ToInput(), cancellationToken);
        var response = output.ToResponse();

        if (!userContext.HasPermission(AppPermissions.PlatformUsers.ViewPii))
        {
            response = response.WithMaskedPii();
        }

        return Ok(response);
    }
}
