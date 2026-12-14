using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Features.Authentication;
using MyProject.WebApi.Features.Authentication.Dtos.External;
using MyProject.WebApi.Features.Authentication.Dtos.SetPassword;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Authentication;

/// <summary>
/// External OAuth2 authentication operations: provider listing, challenge, callback, unlinking, and password setup.
/// </summary>
[ApiController]
[Route("api/auth/external")]
[Tags("Auth - External")]
public class ExternalAuthController(
    IExternalAuthService externalAuthService) : ControllerBase
{
    /// <summary>
    /// Returns the list of enabled external authentication providers.
    /// Clients should call this on startup to determine which OAuth buttons to render.
    /// </summary>
    /// <response code="200">Returns the enabled providers (empty when none is enabled)</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpGet("providers")]
    [ProducesResponseType(typeof(IReadOnlyList<ExternalProviderResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<IReadOnlyList<ExternalProviderResponse>>> GetProviders(
        CancellationToken cancellationToken)
    {
        var providers = await externalAuthService.GetAvailableProvidersAsync(cancellationToken);
        var response = providers.Select(p => p.ToResponse()).ToList();

        return Ok(response);
    }

    /// <summary>
    /// Initiates an external OAuth2 authorization flow by creating a state token
    /// and returning the provider's authorization URL.
    /// </summary>
    /// <response code="200">Returns the provider's authorization URL to send the user to</response>
    /// <response code="400">If validation fails (validation_failed), the redirect URI is not allowed (external_auth_invalid_redirect_uri), or the provider is unknown or not configured (external_auth_provider_not_configured)</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPost("challenge")]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    [ProducesResponseType(typeof(ExternalChallengeResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<ExternalChallengeResponse>> Challenge(
        [FromBody] ExternalChallengeRequest request,
        CancellationToken cancellationToken)
    {
        var result = await externalAuthService.CreateChallengeAsync(request.ToChallengeInput(), cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Ok(new ExternalChallengeResponse { AuthorizationUrl = result.Value.AuthorizationUrl });
    }

    /// <summary>
    /// Handles the OAuth2 callback after provider authorization.
    /// Validates state, exchanges the code, and performs login/linking/creation.
    /// </summary>
    /// <response code="200">Signed in, signed up (isNewUser true) or linked. A sign-in or sign-up carries the access and refresh tokens, also set as HttpOnly cookies when useCookies is true. When the caller was signed in at the challenge or is signed in at the callback, the provider is linked to their account instead (isLinkOnly true): accessToken and refreshToken are null and no authentication cookies are set</response>
    /// <response code="400">If validation fails (validation_failed), the state token is unknown or used (external_auth_invalid_state) or expired (external_auth_state_expired), the provider is not configured (external_auth_provider_not_configured), the code exchange with the provider fails (external_auth_code_exchange_failed), the external account is linked to another user (external_auth_already_linked_to_other_user), an account with the same email exists but the email is not verified on the account or at the provider (external_auth_email_not_verified), or linking or creating the account fails (external_auth_provider_error)</response>
    /// <response code="401">If the account is locked out (auth_login_account_locked)</response>
    /// <response code="404">If the signed-in user linking the provider no longer exists (auth_user_not_found)</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPost("callback")]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    [ProducesResponseType(typeof(ExternalCallbackResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<ExternalCallbackResponse>> Callback(
        [FromBody] ExternalCallbackRequest request,
        [FromQuery] bool useCookies = false,
        CancellationToken cancellationToken = default)
    {
        var result = await externalAuthService.HandleCallbackAsync(
            request.ToCallbackInput(), useCookies, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Ok(result.Value.ToResponse());
    }

    /// <summary>
    /// Unlinks an external provider from the current user's account.
    /// Fails if this is the user's only authentication method.
    /// </summary>
    /// <response code="204">Provider unlinked</response>
    /// <response code="400">If validation fails (validation_failed), the provider is not linked to the account (external_auth_provider_not_linked), it is the last sign-in method of an account without a password (external_auth_cannot_unlink_last_method), or the link could not be removed (external_auth_provider_error)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="404">If the account no longer exists (auth_user_not_found)</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [Authorize]
    [HttpPost("unlink")]
    [EnableRateLimiting(RateLimitPolicies.Sensitive)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult> Unlink(
        [FromBody] ExternalUnlinkRequest request,
        CancellationToken cancellationToken)
    {
        var result = await externalAuthService.UnlinkProviderAsync(request.Provider, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>
    /// Sets an initial password for a passwordless OAuth-created account.
    /// Only available when the user has no password set.
    /// </summary>
    /// <response code="204">Password set</response>
    /// <response code="400">If validation fails (validation_failed), the account already has a password (external_auth_password_already_set), or the password is rejected (external_auth_password_set_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="404">If the account no longer exists (auth_user_not_found)</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [Authorize]
    [HttpPost("set-password")]
    [EnableRateLimiting(RateLimitPolicies.Sensitive)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult> SetPassword(
        [FromBody] SetPasswordRequest request,
        CancellationToken cancellationToken)
    {
        var result = await externalAuthService.SetPasswordAsync(request.ToSetPasswordInput(), cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }
}
