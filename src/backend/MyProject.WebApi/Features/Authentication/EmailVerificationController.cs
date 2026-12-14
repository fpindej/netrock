using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Features.Authentication;
using MyProject.WebApi.Features.Authentication.Dtos.VerifyEmail;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Authentication;

/// <summary>
/// Email verification operations: verify email and resend verification.
/// </summary>
[ApiController]
[Route("api/auth/email")]
[Tags("Auth - Email Verification")]
public class EmailVerificationController(
    IAuthenticationService authenticationService) : ControllerBase
{
    /// <summary>
    /// Verifies a user's email address using a confirmation token received via email.
    /// </summary>
    /// <response code="204">Email verified</response>
    /// <response code="400">If validation fails (validation_failed), the token is unknown, used or expired, its user no longer exists or Identity rejects it (auth_email_verification_failed), or the email is already verified (auth_email_already_verified)</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPost("verify")]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult> Verify([FromBody] VerifyEmailRequest request, CancellationToken cancellationToken)
    {
        var result = await authenticationService.VerifyEmailAsync(request.ToVerifyEmailInput(), cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>
    /// Resends a verification email to the current authenticated user.
    /// Fails if the user's email is already verified.
    /// </summary>
    /// <response code="204">Verification email sent</response>
    /// <response code="400">If the email is already verified (auth_email_already_verified)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated), or the account no longer exists (auth_user_not_found)</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [Authorize]
    [HttpPost("resend-verification")]
    [EnableRateLimiting(RateLimitPolicies.Sensitive)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult> ResendVerification(CancellationToken cancellationToken)
    {
        var result = await authenticationService.ResendVerificationEmailAsync(cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }
}
