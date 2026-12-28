using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Identity;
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
    IUserContext user) : ApiController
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
}
