using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.WebApi.Authorization;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Tenancy;
using MyProject.Shared;
using MyProject.WebApi.Features.Assistant.Dtos.WorkspaceKeys;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Assistant;

/// <summary>Owner controls for credentials that fund members of a single workspace.</summary>
[Route("api/v1/t/{tenantId:workspaceId}/assistant/workspace-keys")]
[Tags("WorkspaceAssistant")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ProducesResponseType(StatusCodes.Status400BadRequest)]
[ProducesResponseType(StatusCodes.Status401Unauthorized)]
[ProducesResponseType(StatusCodes.Status403Forbidden)]
[ProducesResponseType(StatusCodes.Status404NotFound)]
public sealed class WorkspaceAssistantKeysController(IAssistantWorkspaceKeyService keys, IWorkspaceAccess access,
    IUserContext user, IAssistantService assistant) : ApiController
{
    /// <summary>Lists this workspace's provider connections without secrets.</summary>
    /// <response code="200">Approved providers and saved credentials available for removal.</response>
    /// <response code="400">Conflicting selector (bad_request).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Workspace ownership is required (auth_insufficient_permissions).</response>
    /// <response code="404">No active membership (not_found).</response>
    [HttpGet]
    [RequestScope(RequestScopeKind.Workspace)]
    [ProducesResponseType(typeof(AssistantWorkspaceKeysResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListWorkspaceKeys(Guid tenantId, CancellationToken cancellationToken)
    {
        if (user.UserId is not { } account || access.ForMember(tenantId, account) is not { } member)
        {
            return NotFound();
        }
        var result = await keys.ListAsync(tenantId, member.MembershipId, cancellationToken);
        return result.IsSuccess
            ? Ok(new AssistantWorkspaceKeysResponse(result.Value.MembershipId, result.Value.Providers.Select(x =>
                new AssistantWorkspaceKeyResponse(x.Provider, x.Revision, x.HasKey, x.CanSave, x.Usable)).ToList()))
            : ProblemFactory.Create(result.Error, result.ErrorType);
    }

    /// <summary>Adds, replaces or revokes a workspace provider key.</summary>
    /// <remarks>Saving requires recent password sign-in. Revocation remains available. No provider call. Reload after a conflict or lost response.</remarks>
    /// <response code="204">Change and workspace receipt committed.</response>
    /// <response code="400">Invalid change (validation_failed, bad_request, assistant_invalid_configuration).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Owner membership and recent proof for saves (auth_insufficient_permissions, workspace_sign_in_required).</response>
    /// <response code="404">No active membership (not_found).</response>
    /// <response code="409">Stale revision or busy workspace (assistant_configuration_conflict, workspace_change_busy).</response>
    [HttpPut]
    [RequestScope(RequestScopeKind.Workspace)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ChangeWorkspaceKey(Guid tenantId,
        [FromBody] ChangeAssistantWorkspaceKeyRequest request, CancellationToken cancellationToken)
    {
        if (request.Revoke != (request.ApiKey is null))
        {
            return ProblemFactory.Create(ErrorMessages.Assistant.InvalidConfiguration, ErrorType.Validation);
        }
        var result = await keys.ChangeAsync(tenantId, request.ExpectedMembershipId, request.Provider,
            request.ExpectedRevision, request.Revoke ? null : request.ApiKey, cancellationToken);
        return result.IsSuccess ? NoContent() : ProblemFactory.Create(result.Error, result.ErrorType);
    }

    /// <summary>Tests a saved workspace key with one billable request.</summary>
    /// <remarks>Owners only. Sends a fixed question, reserves all four quotas and discards the reply.</remarks>
    /// <response code="204">The selected connection answered successfully.</response>
    /// <response code="400">Invalid selection, confirmation or budget (validation_failed, bad_request, assistant_quota_exceeded).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Workspace owner and assistant access required (auth_insufficient_permissions).</response>
    /// <response code="404">Workspace or selected credential unavailable (not_found, assistant_not_available).</response>
    /// <response code="409">Reservation conflict (assistant_reservation_conflict).</response>
    /// <response code="424">Provider failed (assistant_provider_failed, assistant_no_answer).</response>
    [HttpPost("test")]
    [RequestScope(RequestScopeKind.Workspace)]
    [RequireWorkspacePermission(AppPermissions.Assistant.Use)]
    [EnableRateLimiting(RateLimitPolicies.Assistant)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status424FailedDependency)]
    public async Task<IActionResult> TestWorkspaceKey(Guid tenantId, [FromBody] TestAssistantWorkspaceKeyRequest request,
        CancellationToken cancellationToken)
    {
        if (user.UserId is not { } account || access.ForMember(tenantId, account) is not { } owner
            || owner.MembershipId != request.ExpectedMembershipId)
        {
            return NotFound();
        }
        if (!owner.IsOwner || !request.ConfirmBillable)
        {
            return ProblemFactory.Create(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden);
        }
        var result = await assistant.AskAsync(new AssistantQuestionInput("How do I open Settings?", "en", null)
        {
            Provider = request.Provider,
            Model = request.Model,
            FundingSource = AssistantFundingSource.Workspace,
            CredentialRevision = request.ExpectedRevision,
            IsWorkspaceKeyTest = true
        }, cancellationToken);
        return result.IsSuccess ? NoContent() : ProblemFactory.Create(result.Error, result.ErrorType);
    }
}
