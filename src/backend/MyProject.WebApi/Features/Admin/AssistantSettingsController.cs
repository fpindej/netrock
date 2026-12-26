using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Tenancy;
using MyProject.WebApi.Authorization;
using MyProject.WebApi.Features.Admin.Dtos.AssistantSettings;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Admin;

/// <summary>
/// Platform endpoints for the runtime assistant switch.
/// </summary>
[Route("api/v1/admin")]
[Tags("AssistantSettings")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class AssistantSettingsController(
    IAssistantSettingsService assistantSettingsService,
    IAssistantService assistant,
    IUserContext userContext) : ApiController
{
    /// <summary>
    /// Gets the assistant switch and the reason the assistant is unavailable, if any.
    /// </summary>
    /// <remarks>
    /// The switch is read fresh from the database. A read failure reports the switch as off.
    /// </remarks>
    /// <returns>The assistant settings</returns>
    /// <response code="200">Returns the assistant settings</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpGet("assistant")]
    [RequirePermission(AppPermissions.AssistantSettings.Manage)]
    [ProducesResponseType(typeof(AssistantSettingsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<AssistantSettingsResponse>> GetAssistantSettings(CancellationToken cancellationToken)
    {
        var settings = await assistantSettingsService.GetAsync(cancellationToken);
        return Ok(new AssistantSettingsResponse
        {
            IsEnabled = settings.IsEnabled,
            Availability = settings.Availability,
            Model = settings.Model,
            UpdatedAt = settings.UpdatedAt,
            Configuration = settings.Configuration is { } config ? new AssistantConfigurationResponse
            {
                Provider = config.Provider,
                Providers = config.Providers,
                ModelGrants = config.ModelGrants,
                KeyProviders = config.KeyProviders,
                SelectedModel = config.SelectedModel,
                HasKey = config.HasKey,
                CanRestoreEnvironmentKey = config.CanRestoreEnvironmentKey,
                UserLimit = config.UserLimit,
                DeploymentLimit = config.DeploymentLimit,
                UsedToday = config.UsedToday,
                TimeoutSeconds = config.TimeoutSeconds,
                Revision = config.Revision,
                PersonalKeysEnabled = config.PersonalKeysEnabled,
                CanEnablePersonalKeys = config.CanEnablePersonalKeys
            } : null
        });
    }

    /// <summary>
    /// Turns the assistant on or off for every user.
    /// </summary>
    /// <remarks>
    /// Takes effect on the next request on every API instance, and an answer still in flight when the
    /// assistant is turned off is discarded. Turning it on is refused while the server configuration
    /// disables the assistant or lacks a provider key or model. A change is audited.
    /// </remarks>
    /// <param name="request">The new switch state</param>
    /// <returns>No content on success</returns>
    /// <response code="204">Assistant switch updated</response>
    /// <response code="400">If validation fails (validation_failed), the server configuration disables the assistant (assistant_disabled_by_environment), or no provider key or model is configured (assistant_not_configured)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    [RequestScope(RequestScopeKind.Platform)]
    [HttpPut("assistant")]
    [RequirePermission(AppPermissions.AssistantSettings.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult> UpdateAssistantSettings(
        [FromBody] UpdateAssistantSettingsRequest request,
        CancellationToken cancellationToken)
    {
        var result = await assistantSettingsService.SetEnabledAsync(
            userContext.AuthenticatedUserId, request.IsEnabled, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>Updates the connection, credential, daily limits or personal key switch.</summary>
    /// <remarks>
    /// Turning personal keys on is refused when server policy does not allow it. Turning them off keeps saved
    /// keys, which owners can still remove, and stops answers in flight on every connection.
    /// </remarks>
    /// <response code="204">Saved</response>
    /// <response code="400">Invalid input (validation_failed) or configuration (assistant_invalid_configuration)</response>
    /// <response code="401">Not authenticated (auth_not_authenticated)</response>
    /// <response code="403">Management permission required (auth_insufficient_permissions)</response>
    /// <response code="409">Stale configuration (assistant_configuration_conflict)</response>
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [RequestScope(RequestScopeKind.Platform)]
    [HttpPut("assistant/configuration")]
    [RequirePermission(AppPermissions.AssistantSettings.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult> ConfigureAssistant([FromBody] UpdateAssistantConfigurationRequest request, CancellationToken cancellationToken)
    {
        var result = await assistantSettingsService.ConfigureAsync(userContext.AuthenticatedUserId, request.ToInput(), cancellationToken);
        return result.IsSuccess ? NoContent() : ProblemFactory.Create(result.Error, result.ErrorType);
    }

    /// <summary>Tests the saved connection and discards the reply.</summary>
    /// <remarks>Uses a fixed message, requires both switches on and consumes quota.</remarks>
    /// <response code="204">Connection succeeded</response>
    /// <response code="400">Daily limit reached (assistant_quota_exceeded)</response>
    /// <response code="401">Not authenticated (auth_not_authenticated)</response>
    /// <response code="403">Management permission required (auth_insufficient_permissions)</response>
    /// <response code="404">Assistant unavailable (assistant_not_available)</response>
    /// <response code="424">Provider failed (assistant_provider_failed), timed out (assistant_provider_timeout) or gave no answer (assistant_no_answer)</response>
    /// <response code="409">Retry a busy quota reservation (assistant_reservation_conflict)</response>
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    // This platform operation still reserves the calling user's assistant quota.
    [RequestScope(RequestScopeKind.Legacy)]
    [HttpPost("assistant/test")]
    [RequirePermission(AppPermissions.AssistantSettings.Manage)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status424FailedDependency)]
    public async Task<ActionResult> TestAssistantConnection(CancellationToken cancellationToken)
    {
        var result = await assistant.AskAsync(new AssistantQuestionInput("How do I open Settings?", "en", null), cancellationToken);
        return result.IsSuccess ? NoContent() : ProblemFactory.Create(result.Error, result.ErrorType);
    }
}
