using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Features.Assistant.Tools;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Tenancy;
using MyProject.WebApi.Authorization;
using MyProject.WebApi.Features.Assistant.Dtos.Tools;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Assistant;

/// <summary>
/// User-triggered assistant tools and explicitly approved actions. Off unless the environment sets
/// <c>Assistant:AllowTools</c> (and <c>Assistant:AllowActions</c> for actions) and the assistant is available.
/// Nothing here contacts the provider or sends tool output to a model.
/// </summary>
[Tags("Assistant")]
[Route("api/v1/assistant/tools")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class AssistantToolsController(IAssistantToolService toolService) : ApiController
{
    /// <summary>
    /// Lists recurring jobs for the assistant as safe, bounded projections.
    /// </summary>
    /// <remarks>
    /// Returns at most 100 jobs ordered by identifier, with schedule and state only: no arguments, background job
    /// ids or error text. Requires the assistant tools opt-in, an available assistant and jobs.view. Treat values as
    /// untrusted text.
    /// </remarks>
    /// <returns>The jobs</returns>
    /// <response code="200">Returns the jobs</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If assistant tools are disabled, not configured or turned off (assistant_not_available)</response>
    [RequestScope(RequestScopeKind.Legacy)]
    [HttpGet("jobs")]
    [RequirePermission(AppPermissions.Assistant.Use)]
    [RequirePermission(AppPermissions.Assistant.Tools)]
    [RequirePermission(AppPermissions.Jobs.View)]
    [ProducesResponseType(typeof(AssistantJobListResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AssistantJobListResponse>> ListJobs(CancellationToken cancellationToken)
    {
        var result = await toolService.ListJobsAsync(cancellationToken);
        return result.IsSuccess ? Ok(result.Value.ToResponse()) : ProblemFactory.Create(result.Error, result.ErrorType);
    }

    /// <summary>
    /// Reads one recurring job and its recent runs for the assistant.
    /// </summary>
    /// <remarks>
    /// Returns the job and at most 10 recent runs with status, time and duration only: no exception text or
    /// background job ids. Requires the assistant tools opt-in, an available assistant and jobs.view.
    /// </remarks>
    /// <param name="jobId">The recurring job identifier</param>
    /// <returns>The job and its recent runs</returns>
    /// <response code="200">Returns the job</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If assistant tools are unavailable (assistant_not_available) or the job does not exist (jobs_not_found)</response>
    [RequestScope(RequestScopeKind.Legacy)]
    [HttpGet("jobs/{jobId:jobId}")]
    [RequirePermission(AppPermissions.Assistant.Use)]
    [RequirePermission(AppPermissions.Assistant.Tools)]
    [RequirePermission(AppPermissions.Jobs.View)]
    [ProducesResponseType(typeof(AssistantJobDetailResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AssistantJobDetailResponse>> GetJob(string jobId, CancellationToken cancellationToken)
    {
        var result = await toolService.GetJobAsync(jobId, cancellationToken);
        return result.IsSuccess ? Ok(result.Value.ToResponse()) : ProblemFactory.Create(result.Error, result.ErrorType);
    }

    /// <summary>
    /// Proposes pausing or resuming a recurring job, pending explicit confirmation.
    /// </summary>
    /// <remarks>
    /// Changes nothing. Issues a single-use approval token that expires after 5 minutes and is bound to the caller,
    /// the scope, the operation, the job, its current state and the assistant connection, and replaces the caller's
    /// earlier outstanding proposal. Requires the assistant actions opt-in, assistant.actions, jobs.view and
    /// jobs.manage. Keep the token in memory only.
    /// </remarks>
    /// <param name="jobId">The recurring job identifier</param>
    /// <param name="request">The proposed operation</param>
    /// <returns>The proposal and its approval token</returns>
    /// <response code="201">Returns the proposal</response>
    /// <response code="400">If validation fails (validation_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If assistant actions are unavailable (assistant_not_available) or the job does not exist (jobs_not_found)</response>
    /// <response code="409">If the job is already in the requested state (assistant_action_stale)</response>
    [RequestScope(RequestScopeKind.Legacy)]
    [HttpPost("jobs/{jobId:jobId}/proposals")]
    [RequirePermission(AppPermissions.Assistant.Use)]
    [RequirePermission(AppPermissions.Assistant.Tools)]
    [RequirePermission(AppPermissions.Assistant.Actions)]
    [RequirePermission(AppPermissions.Jobs.View)]
    [RequirePermission(AppPermissions.Jobs.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(typeof(AssistantActionProposalResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AssistantActionProposalResponse>> ProposeJobAction(
        string jobId, [FromBody] ProposeJobActionRequest request, CancellationToken cancellationToken)
    {
        var result = await toolService.ProposeJobActionAsync(jobId, request.Operation, cancellationToken);
        return result.IsSuccess
            ? StatusCode(StatusCodes.Status201Created, result.Value.ToResponse())
            : ProblemFactory.Create(result.Error, result.ErrorType);
    }

    /// <summary>
    /// Confirms a proposed job action and performs it.
    /// </summary>
    /// <remarks>
    /// Consumes the approval first, so it is never accepted twice, even when the action then fails. The operation
    /// and job must match the proposal exactly. Permissions, the assistant switch and connection, and the job's
    /// state are checked again. An unknown, used, expired, foreign, changed or invalidated approval gets the same
    /// assistant_approval_invalid response.
    /// </remarks>
    /// <param name="request">The approval token and the proposed operation and job</param>
    /// <returns>The job's state after the action</returns>
    /// <response code="200">Returns the outcome</response>
    /// <response code="400">If validation fails (validation_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If assistant actions are unavailable (assistant_not_available) or the job no longer exists (jobs_not_found)</response>
    /// <response code="409">If the approval is not valid (assistant_approval_invalid) or the job changed since the proposal (assistant_action_stale)</response>
    [RequestScope(RequestScopeKind.Legacy)]
    [HttpPost("actions/confirm")]
    [RequirePermission(AppPermissions.Assistant.Use)]
    [RequirePermission(AppPermissions.Assistant.Tools)]
    [RequirePermission(AppPermissions.Assistant.Actions)]
    [RequirePermission(AppPermissions.Jobs.View)]
    [RequirePermission(AppPermissions.Jobs.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(typeof(AssistantActionResultResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AssistantActionResultResponse>> ConfirmJobAction(
        [FromBody] ConfirmJobActionRequest request, CancellationToken cancellationToken)
    {
        var result = await toolService.ConfirmJobActionAsync(request.ToInput(), cancellationToken);
        return result.IsSuccess ? Ok(result.Value.ToResponse()) : ProblemFactory.Create(result.Error, result.ErrorType);
    }

    /// <summary>
    /// Withdraws the caller's outstanding job action proposal.
    /// </summary>
    /// <remarks>
    /// Idempotent: succeeds when the approval is unknown, already used or belongs to someone else, and changes
    /// nothing in that case. Works while the assistant is turned off.
    /// </remarks>
    /// <param name="request">The approval token</param>
    /// <response code="204">The proposal is withdrawn or no longer exists</response>
    /// <response code="400">If validation fails (validation_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If the request is outside a supported scope (assistant_not_available)</response>
    [RequestScope(RequestScopeKind.Legacy)]
    [HttpPost("actions/cancel")]
    [RequirePermission(AppPermissions.Assistant.Use)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> CancelJobAction(
        [FromBody] CancelJobActionRequest request, CancellationToken cancellationToken)
    {
        var result = await toolService.CancelJobActionAsync(request.ApprovalToken, cancellationToken);
        return result.IsSuccess ? NoContent() : ProblemFactory.Create(result.Error, result.ErrorType);
    }
}
