using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Features.Authentication;
using MyProject.WebApi.Features.Authentication.Dtos.Login;
using MyProject.WebApi.Features.Authentication.Dtos.TwoFactor;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Authentication;

/// <summary>
/// Two-factor authentication operations: 2FA login, setup, disable, and recovery code management.
/// </summary>
[ApiController]
[Route("api/auth/two-factor")]
[Tags("Auth - Two-Factor")]
public class TwoFactorController(
    IAuthenticationService authenticationService,
    ITwoFactorService twoFactorService) : ControllerBase
{
    /// <summary>
    /// Completes a two-factor login using a TOTP code from an authenticator app.
    /// </summary>
    /// <response code="200">Signed in: the body carries the access and refresh tokens, also set as HttpOnly cookies when useCookies is true; requiresTwoFactor is always false here</response>
    /// <response code="400">If validation fails (validation_failed)</response>
    /// <response code="401">If the challenge token is unknown, used or expired (two_factor_challenge_not_found), the challenge has too many failed attempts and a new login is needed (two_factor_challenge_locked), the code is wrong, which counts as a failed attempt (two_factor_invalid_code), or the user no longer exists (auth_user_not_found)</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPost("login")]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    [ProducesResponseType(typeof(AuthenticationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<AuthenticationResponse>> Login(
        [FromBody] TwoFactorLoginRequest request,
        [FromQuery] bool useCookies = false,
        CancellationToken cancellationToken = default)
    {
        var result = await authenticationService.CompleteTwoFactorLoginAsync(
            request.ChallengeToken, request.Code, useCookies, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Ok(result.Value.ToResponse());
    }

    /// <summary>
    /// Completes a two-factor login using a one-time recovery code.
    /// </summary>
    /// <response code="200">Signed in: the body carries the access and refresh tokens, also set as HttpOnly cookies when useCookies is true; requiresTwoFactor is always false here. The recovery code is used up</response>
    /// <response code="400">If validation fails (validation_failed)</response>
    /// <response code="401">If the challenge token is unknown, used or expired (two_factor_challenge_not_found), the challenge has too many failed attempts and a new login is needed (two_factor_challenge_locked), the recovery code is wrong or already used, which counts as a failed attempt (two_factor_recovery_code_invalid), or the user no longer exists (auth_user_not_found)</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPost("login/recovery")]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    [ProducesResponseType(typeof(AuthenticationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<AuthenticationResponse>> RecoveryLogin(
        [FromBody] TwoFactorRecoveryLoginRequest request,
        [FromQuery] bool useCookies = false,
        CancellationToken cancellationToken = default)
    {
        var result = await authenticationService.CompleteTwoFactorRecoveryLoginAsync(
            request.ChallengeToken, request.RecoveryCode, useCookies, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Ok(result.Value.ToResponse());
    }

    /// <summary>
    /// Generates an authenticator key and URI for setting up 2FA.
    /// </summary>
    /// <response code="200">Returns the authenticator key and otpauth URI; every call replaces the key of an unfinished setup</response>
    /// <response code="400">If two-factor authentication is already enabled (two_factor_already_enabled) or no key could be generated (two_factor_setup_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated), or the account no longer exists (auth_user_not_found)</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [Authorize]
    [HttpPost("setup")]
    [EnableRateLimiting(RateLimitPolicies.Sensitive)]
    [ProducesResponseType(typeof(TwoFactorSetupResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<TwoFactorSetupResponse>> Setup(CancellationToken cancellationToken)
    {
        var result = await twoFactorService.SetupAsync(cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Ok(result.Value.ToResponse());
    }

    /// <summary>
    /// Verifies a TOTP code to complete 2FA setup and returns recovery codes.
    /// </summary>
    /// <response code="200">Two-factor authentication enabled: returns the recovery codes</response>
    /// <response code="400">If validation fails (validation_failed), two-factor authentication is already enabled (two_factor_already_enabled), the code is wrong (two_factor_verification_failed), or it could not be enabled (two_factor_setup_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated), or the account no longer exists (auth_user_not_found)</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [Authorize]
    [HttpPost("verify-setup")]
    [EnableRateLimiting(RateLimitPolicies.Sensitive)]
    [ProducesResponseType(typeof(TwoFactorVerifySetupResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<TwoFactorVerifySetupResponse>> VerifySetup(
        [FromBody] TwoFactorVerifySetupRequest request,
        CancellationToken cancellationToken)
    {
        var result = await twoFactorService.VerifySetupAsync(request.Code, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Ok(result.Value.ToResponse());
    }

    /// <summary>
    /// Disables two-factor authentication for the current user. Requires password confirmation.
    /// </summary>
    /// <response code="204">Two-factor authentication disabled</response>
    /// <response code="400">If validation fails (validation_failed), two-factor authentication is not enabled (two_factor_not_enabled), the password is wrong (auth_password_incorrect), or it could not be disabled (two_factor_disable_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated), or the account no longer exists (auth_user_not_found)</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [Authorize]
    [HttpPost("disable")]
    [EnableRateLimiting(RateLimitPolicies.Sensitive)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult> Disable(
        [FromBody] TwoFactorDisableRequest request,
        CancellationToken cancellationToken)
    {
        var result = await twoFactorService.DisableAsync(request.Password, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>
    /// Regenerates two-factor recovery codes. Requires password confirmation.
    /// </summary>
    /// <response code="200">Returns the new recovery codes; the previous ones no longer work</response>
    /// <response code="400">If validation fails (validation_failed), two-factor authentication is not enabled (two_factor_not_enabled), or the password is wrong (auth_password_incorrect)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated), or the account no longer exists (auth_user_not_found)</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [Authorize]
    [HttpPost("recovery-codes")]
    [EnableRateLimiting(RateLimitPolicies.Sensitive)]
    [ProducesResponseType(typeof(TwoFactorVerifySetupResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<TwoFactorVerifySetupResponse>> RegenerateCodes(
        [FromBody] TwoFactorRegenerateCodesRequest request,
        CancellationToken cancellationToken)
    {
        var result = await twoFactorService.RegenerateRecoveryCodesAsync(request.Password, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Ok(result.Value.ToResponse());
    }
}
