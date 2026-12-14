using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Features.Authentication;
using MyProject.Application.Features.Captcha;
using MyProject.Shared;
using MyProject.WebApi.Features.Authentication.Dtos.ChangePassword;
using MyProject.WebApi.Features.Authentication.Dtos.ForgotPassword;
using MyProject.WebApi.Features.Authentication.Dtos.ResetPassword;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Authentication;

/// <summary>
/// Password management operations: forgot password, reset password, and change password.
/// </summary>
[ApiController]
[Route("api/auth/password")]
[Tags("Auth - Password")]
public class PasswordController(
    IAuthenticationService authenticationService,
    ICaptchaService captchaService) : ControllerBase
{
    /// <summary>
    /// Initiates a password reset flow by sending a reset link to the provided email address.
    /// Always returns 204 regardless of whether the email exists to prevent user enumeration.
    /// </summary>
    /// <response code="204">Request accepted whether or not the email belongs to an account; a reset link is emailed when it does</response>
    /// <response code="400">If validation fails (validation_failed) or the CAPTCHA token is rejected (auth_captcha_invalid)</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPost("forgot")]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult> Forgot([FromBody] ForgotPasswordRequest request, CancellationToken cancellationToken)
    {
        if (!await captchaService.ValidateTokenAsync(request.CaptchaToken, cancellationToken))
        {
            return ProblemFactory.Create(ErrorMessages.Auth.CaptchaInvalid, ErrorType.Validation);
        }

        await authenticationService.ForgotPasswordAsync(request.Email, cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Resets a user's password using a token received via email.
    /// Revokes all existing refresh tokens to force re-authentication on other devices.
    /// </summary>
    /// <response code="204">Password reset; every refresh token of the user is revoked</response>
    /// <response code="400">If validation fails (validation_failed), the reset token is unknown, used or expired or its user no longer exists (auth_reset_password_failed), the reset token is rejected by Identity (auth_reset_password_token_invalid), or the new password breaks the password policy (auth_password_policy_violation)</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPost("reset")]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult> Reset([FromBody] ResetPasswordRequest request, CancellationToken cancellationToken)
    {
        var result = await authenticationService.ResetPasswordAsync(request.ToResetPasswordInput(), cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>
    /// Changes the current authenticated user's password.
    /// Revokes all existing refresh tokens to force re-authentication on other devices.
    /// </summary>
    /// <response code="204">Password changed; every refresh token of the user is revoked</response>
    /// <response code="400">If validation fails (validation_failed), the current password is wrong (auth_password_incorrect), or the new password breaks the password policy (auth_password_policy_violation)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated), or the account no longer exists (auth_user_not_found)</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [Authorize]
    [HttpPost("change")]
    [EnableRateLimiting(RateLimitPolicies.Sensitive)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult> Change([FromBody] ChangePasswordRequest request, CancellationToken cancellationToken)
    {
        var result = await authenticationService.ChangePasswordAsync(request.ToChangePasswordInput(), cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }
}
