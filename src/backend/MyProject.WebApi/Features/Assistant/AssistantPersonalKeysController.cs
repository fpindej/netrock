using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Tenancy;
using MyProject.WebApi.Authorization;
using MyProject.WebApi.Features.Assistant.Dtos.PersonalKeys;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Assistant;

/// <summary>Manage the current user's own provider credentials.</summary>
[Route("api/v1/assistant/personal-keys")]
[Tags("Assistant")]
public sealed class AssistantPersonalKeysController(IAssistantPersonalKeyService personalKeys) : ApiController
{
    /// <summary>Lists the caller's personal assistant keys without their secrets.</summary>
    /// <remarks>Keys can still be listed for removal while personal billing is disabled.</remarks>
    /// <response code="200">The caller's key metadata and current policy</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If the scope is unsupported (assistant_not_available)</response>
    [RequestScope(RequestScopeKind.Legacy)]
    [HttpGet]
    [RequirePermission(AppPermissions.Assistant.Use)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(AssistantPersonalKeysResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AssistantPersonalKeysResponse>> ListPersonalKeys(CancellationToken cancellationToken)
    {
        var result = await personalKeys.ListAsync(cancellationToken);
        if (result.IsFailure)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Ok(new AssistantPersonalKeysResponse
        {
            Allowed = result.Value.Allowed,
            Keys = result.Value.Keys.Select(key => new AssistantPersonalKeyResponse
            {
                Provider = key.Provider,
                Revision = key.Revision,
                Usable = key.Usable
            }).ToArray()
        });
    }

    /// <summary>Adds or rotates the caller's key for an approved assistant provider.</summary>
    /// <response code="204">Saved</response>
    /// <response code="400">If validation fails (validation_failed) or the provider is not approved (assistant_invalid_configuration)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated) or the account no longer exists (auth_user_not_found)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If personal keys are unavailable (assistant_not_available)</response>
    /// <response code="409">If the credential has changed (assistant_configuration_conflict)</response>
    [RequestScope(RequestScopeKind.Legacy)]
    [HttpPut]
    [RequirePermission(AppPermissions.Assistant.Use)]
    [RequirePermission(AppPermissions.Assistant.PersonalKeys)]
    [EnableRateLimiting(RateLimitPolicies.Sensitive)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> SavePersonalKey([FromBody] SaveAssistantPersonalKeyRequest request, CancellationToken cancellationToken)
    {
        var result = await personalKeys.SaveAsync(request.Provider, request.ApiKey, request.Revision, cancellationToken);
        return result.IsSuccess ? NoContent() : ProblemFactory.Create(result.Error, result.ErrorType);
    }

    /// <summary>Removes the caller's stored key for the specified revision.</summary>
    /// <remarks>This removes the local copy. Revoke the original credential at the provider separately.</remarks>
    /// <response code="204">Removed</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If the scope is unsupported (assistant_not_available)</response>
    /// <response code="409">If the credential does not match the caller's current version (assistant_configuration_conflict)</response>
    [RequestScope(RequestScopeKind.Legacy)]
    [HttpDelete("{revision:guid}")]
    [RequirePermission(AppPermissions.Assistant.Use)]
    [EnableRateLimiting(RateLimitPolicies.Sensitive)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> RevokePersonalKey(Guid revision, CancellationToken cancellationToken)
    {
        var result = await personalKeys.RevokeAsync(revision, cancellationToken);
        return result.IsSuccess ? NoContent() : ProblemFactory.Create(result.Error, result.ErrorType);
    }
}
