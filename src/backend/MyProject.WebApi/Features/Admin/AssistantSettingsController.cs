using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.WebApi.Authorization;
using MyProject.WebApi.Features.Admin.Dtos.AssistantSettings;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Admin;

/// <summary>
/// Platform endpoints for the runtime assistant switch.
/// </summary>
[Route("api/v1/admin")]
[Tags("AssistantSettings")]
public class AssistantSettingsController(
    IAssistantSettingsService assistantSettingsService,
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
            UpdatedAt = settings.UpdatedAt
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
}
