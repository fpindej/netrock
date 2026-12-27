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

/// <summary>
/// Time-limited, read-only operator diagnostics for one workspace. A grant is not impersonation: it never sets the
/// request's workspace authority and exposes aggregate counts only. The holder exits through the account endpoint.
/// </summary>
[Route("api/v1/admin")]
[Tags("WorkspaceSupport")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ProducesResponseType(StatusCodes.Status400BadRequest)]
[ProducesResponseType(StatusCodes.Status401Unauthorized)]
[ProducesResponseType(StatusCodes.Status403Forbidden)]
public sealed class WorkspaceSupportController(IWorkspaceSupportGrants support) : ApiController
{
    /// <summary>Lists every open support grant, the caller's own and its peers'.</summary>
    /// <remarks>
    /// Identifiers, the fixed reason and the deadlines only, never workspace data, earliest deadline first. The
    /// caller's own grant is the one whose <c>operatorUserId</c> is the caller's user ID. <c>canInspect</c> is true
    /// only for the grant this exact session started and can read; session identifiers are never returned.
    /// </remarks>
    /// <response code="200">Open grants by deadline.</response>
    /// <response code="400">Unexpected workspace selector (bad_request).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">An eligible platform operator is required (auth_insufficient_permissions).</response>
    [HttpGet("workspace-support")]
    [RequestScope(RequestScopeKind.Platform)]
    [RequirePermission(AppPermissions.Workspaces.Manage)]
    [ProducesResponseType(typeof(WorkspaceSupportGrantResponse[]), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListSupportGrants(CancellationToken cancellationToken)
    {
        if (await WorkspaceRoute.HasUnexpectedInputAsync(Request, cancellationToken))
        {
            return BadRequest();
        }

        var (outcome, grants) = await support.ListOpenAsync(cancellationToken);
        return grants is null
            ? Failure(outcome)
            : Ok(grants.Select(g => new WorkspaceSupportGrantResponse(g.Id, g.OperatorUserId, g.TenantId,
                g.Reason.ToString(), g.StartedAt, g.ExpiresAt, g.CanInspect)).ToArray());
    }

    /// <summary>Starts read-only diagnostic access to one workspace for this session.</summary>
    /// <remarks>
    /// The grant is bound to the caller's current session and ends after a fixed lifetime with no extension. An
    /// operator holds one open grant at a time. The reason is one of the fixed values, matched case-sensitively.
    /// </remarks>
    /// <response code="201">Grant started. The receipt confers no workspace authority.</response>
    /// <response code="400">Invalid reason, body or selector (bad_request, validation_failed).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">An eligible operator with a recent sign-in is required (auth_insufficient_permissions, workspace_sign_in_required).</response>
    /// <response code="404">Workspace unavailable (not_found).</response>
    /// <response code="409">An open grant is already held or concurrent change (workspace_support_conflict, workspace_change_busy).</response>
    [HttpPost("workspaces/{id:workspaceId}/support")]
    [RequestScope(RequestScopeKind.Platform)]
    [RequirePermission(AppPermissions.Workspaces.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(typeof(WorkspaceSupportReceiptResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> StartWorkspaceSupport(Guid id, [FromBody] StartWorkspaceSupportRequest request,
        CancellationToken cancellationToken)
    {
        if (WorkspaceRoute.HasCompetingSelector(Request) || request.ParsedReason is not { } reason)
        {
            return BadRequest();
        }

        var result = await support.StartAsync(id, reason, cancellationToken);
        return result is { Outcome: SupportGrantOutcome.Success, GrantId: { } grantId, TenantId: { } tenantId, ExpiresAt: { } expiresAt }
            ? StatusCode(StatusCodes.Status201Created, new WorkspaceSupportReceiptResponse(grantId, tenantId, expiresAt))
            : Failure(result.Outcome);
    }

    /// <summary>Reads aggregate diagnostics under the caller's open support grant.</summary>
    /// <remarks>
    /// Only the session that started the grant can read it, and every read rechecks the session, operator authority,
    /// grant and installation mode. Counts only: no member, role, invitation or audit detail.
    /// </remarks>
    /// <response code="200">Current aggregate state of the grant's workspace.</response>
    /// <response code="400">Unexpected workspace selector (bad_request).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">An eligible platform operator is required (auth_insufficient_permissions).</response>
    /// <response code="404">No open grant of this session, or workspace unavailable (not_found).</response>
    [HttpGet("workspace-support/{grantId:guid}")]
    [RequestScope(RequestScopeKind.Platform)]
    [RequirePermission(AppPermissions.Workspaces.Manage)]
    [ProducesResponseType(typeof(WorkspaceSupportDiagnosticsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetWorkspaceSupportDiagnostics(Guid grantId, CancellationToken cancellationToken)
    {
        if (await WorkspaceRoute.HasUnexpectedInputAsync(Request, cancellationToken))
        {
            return BadRequest();
        }

        var (outcome, d) = await support.ReadDiagnosticsAsync(grantId, cancellationToken);
        return d is null
            ? Failure(outcome)
            : Ok(new WorkspaceSupportDiagnosticsResponse(d.GrantId, d.TenantId, d.Name, d.Status, d.ExpiresAt,
                d.MemberCount, d.SuspendedMemberCount, d.OwnerCount, d.SuspendedOwnerCount, d.RecoverableOwnerCount));
    }

    /// <summary>Ends another operator's open support grant.</summary>
    /// <remarks>
    /// For peer review. The caller's own grant conflicts: the holder uses the account exit endpoint instead. An
    /// already expired grant is recorded as expired.
    /// </remarks>
    /// <response code="204">Grant ended.</response>
    /// <response code="400">Unexpected body or selector (bad_request).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">An eligible operator with a recent sign-in is required (auth_insufficient_permissions, workspace_sign_in_required).</response>
    /// <response code="404">No open grant (not_found).</response>
    /// <response code="409">The caller's own grant or concurrent change (workspace_support_conflict, workspace_change_busy).</response>
    [HttpPost("workspace-support/{grantId:guid}/revoke")]
    [RequestScope(RequestScopeKind.Platform)]
    [RequirePermission(AppPermissions.Workspaces.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RevokeWorkspaceSupport(Guid grantId, CancellationToken cancellationToken)
    {
        if (await WorkspaceRoute.HasUnexpectedInputAsync(Request, cancellationToken))
        {
            return BadRequest();
        }

        var result = await support.RevokeAsync(grantId, cancellationToken);
        return result.Outcome == SupportGrantOutcome.Success ? NoContent() : Failure(result.Outcome);
    }

    private IActionResult Failure(SupportGrantOutcome outcome) => outcome switch
    {
        SupportGrantOutcome.Unavailable or SupportGrantOutcome.Missing => NotFound(),
        SupportGrantOutcome.Unauthenticated => ProblemFactory.Create(ErrorMessages.Auth.NotAuthenticated, ErrorType.Unauthorized),
        SupportGrantOutcome.Forbidden => ProblemFactory.Create(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden),
        SupportGrantOutcome.ReauthenticationRequired => ProblemFactory.Create(ErrorMessages.Workspace.SignInRequired, ErrorType.Forbidden),
        SupportGrantOutcome.Conflict => ProblemFactory.Create(ErrorMessages.Workspace.SupportConflict, ErrorType.Conflict),
        SupportGrantOutcome.Busy => ProblemFactory.Create(ErrorMessages.Workspace.ChangeBusy, ErrorType.Conflict),
        _ => throw new InvalidOperationException("Invalid support grant result.")
    };
}
