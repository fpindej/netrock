using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Cookies.Constants;
using MyProject.Application.Features.Authentication;
using MyProject.Application.Features.Captcha;
using MyProject.Shared;
using MyProject.WebApi.Features.Authentication.Dtos.Login;
using MyProject.WebApi.Features.Authentication.Dtos.Register;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Authentication;

/// <summary>
/// Core authentication operations: login, registration, token refresh, and logout.
/// Supports both cookie-based (web) and Bearer token (mobile/API) authentication.
/// </summary>
[ApiController]
[Route("api/auth")]
[Tags("Auth")]
public class AuthController(
    IAuthenticationService authenticationService,
    ICaptchaService captchaService) : ControllerBase
{
    /// <summary>
    /// Authenticates a user and returns JWT tokens, or a 2FA challenge if two-factor is enabled.
    /// The tokens are returned in the response body and, when useCookies is true, also set as HttpOnly cookies, except on a 2FA challenge (see the 200 response).
    /// </summary>
    /// <response code="200">Signed in: the body carries the access and refresh tokens, also set as HttpOnly cookies when useCookies is true. If the account has two-factor authentication enabled, requiresTwoFactor is true instead, accessToken and refreshToken are empty strings, challengeToken carries the token for POST /api/auth/two-factor/login or /api/auth/two-factor/login/recovery, and no authentication cookies are set</response>
    /// <response code="400">If validation fails (validation_failed)</response>
    /// <response code="401">If the username or password is wrong or the account is locked out (auth_login_invalid_credentials). A locked account gets the same response whether the password is right or wrong, and repeated failures lock it temporarily and email its owner</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPost("login")]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    [ProducesResponseType(typeof(AuthenticationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<AuthenticationResponse>> Login(
        [FromBody] LoginRequest request,
        [FromQuery] bool useCookies = false,
        CancellationToken cancellationToken = default)
    {
        var result = await authenticationService.Login(request.Username, request.Password, useCookies, request.RememberMe, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Ok(result.Value.ToResponse());
    }

    /// <summary>
    /// Refreshes the authentication tokens using a refresh token.
    /// For web clients, the refresh token is read from cookies. For mobile/API clients, pass it in the request body.
    /// When useCookies is true, new tokens are also set as HttpOnly cookies.
    /// </summary>
    /// <response code="200">Returns a new access and refresh token pair, also set as HttpOnly cookies when useCookies is true; the presented refresh token is used up, but presenting it again within the short reuse grace period (a concurrent refresh, such as from two tabs) also returns a new pair</response>
    /// <response code="400">If validation fails (validation_failed)</response>
    /// <response code="401">If no refresh token was sent in the body or the cookie (auth_token_missing), the refresh token is unknown (auth_token_not_found), revoked (auth_token_invalidated) or expired (auth_token_expired), a used refresh token was presented again after the reuse grace period or too many times within it, which revokes every session of the user (auth_token_reused), or its user no longer exists (auth_token_user_not_found)</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPost("refresh")]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    [ProducesResponseType(typeof(AuthenticationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<AuthenticationResponse>> Refresh(
        [FromBody] RefreshRequest? request,
        [FromQuery] bool useCookies = false,
        CancellationToken cancellationToken = default)
    {
        var refreshToken = request?.RefreshToken;
        if (string.IsNullOrEmpty(refreshToken))
        {
            Request.Cookies.TryGetValue(CookieNames.RefreshToken, out refreshToken);
        }

        if (string.IsNullOrEmpty(refreshToken))
        {
            return ProblemFactory.Create(ErrorMessages.Auth.TokenMissing, ErrorType.Unauthorized);
        }

        var result = await authenticationService.RefreshTokenAsync(refreshToken, useCookies, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Ok(result.Value.ToResponse());
    }

    /// <summary>
    /// Logs out the current user by revoking refresh tokens and clearing authentication cookies.
    /// </summary>
    /// <response code="204">Signed out: every refresh token of the user is revoked and the authentication cookies are cleared</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [Authorize]
    [HttpPost("logout")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult> Logout(CancellationToken cancellationToken)
    {
        await authenticationService.Logout(cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Registers a new user account.
    /// </summary>
    /// <response code="201">Account created: the body carries the new user's ID. No Location header is sent, because the account has no anonymously readable endpoint: sign in and use GET /api/users/me</response>
    /// <response code="400">If validation fails (validation_failed), the CAPTCHA token is rejected (auth_captcha_invalid), the account cannot be created, also when the email or phone number is taken (auth_registration_invalid), or the default role could not be assigned, in which case no account is created (auth_register_role_assign_failed)</response>
    /// <response code="429">If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait</response>
    [HttpPost("register")]
    [EnableRateLimiting(RateLimitPolicies.Registration)]
    [ProducesResponseType(typeof(RegisterResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<RegisterResponse>> Register([FromBody] RegisterRequest request, CancellationToken cancellationToken)
    {
        if (!await captchaService.ValidateTokenAsync(request.CaptchaToken, cancellationToken))
        {
            return ProblemFactory.Create(ErrorMessages.Auth.CaptchaInvalid, ErrorType.Validation);
        }

        var result = await authenticationService.Register(request.ToRegisterInput(), cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        var response = new RegisterResponse { Id = result.Value };
        return StatusCode(StatusCodes.Status201Created, response);
    }
}
