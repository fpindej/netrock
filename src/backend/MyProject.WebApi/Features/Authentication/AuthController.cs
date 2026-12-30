using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Cookies.Constants;
using MyProject.Application.Features.Authentication;
using MyProject.Application.Features.Captcha;
using MyProject.Infrastructure.Tenancy;
using MyProject.Shared;
using MyProject.WebApi.Features.Authentication.Dtos.Login;
using MyProject.WebApi.Features.Authentication.Dtos.Logout;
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
    ICaptchaService captchaService,
    TimeProvider timeProvider) : ControllerBase
{
    /// <summary>
    /// Authenticates a user and returns JWT tokens or a 2FA challenge.
    /// </summary>
    /// <remarks>
    /// Authenticates a user and returns JWT tokens, or a 2FA challenge if two-factor is enabled. Without
    /// useCookies the tokens are returned in the response body. With useCookies=true they are set only as
    /// HttpOnly cookies and the body carries empty token strings, so page script never sees them. A 2FA
    /// challenge sets no cookies either way (see the 200 response).
    /// </remarks>
    /// <response code="200">Signed in: without useCookies the body carries the access and refresh tokens; with useCookies=true they are set only as HttpOnly cookies and accessToken and refreshToken are empty strings. If the account has two-factor authentication enabled, requiresTwoFactor is true instead, accessToken and refreshToken are empty strings, challengeToken carries the token for POST /api/auth/two-factor/login or /api/auth/two-factor/login/recovery, and no authentication cookies are set</response>
    /// <response code="400">If validation fails (validation_failed)</response>
    /// <response code="401">If the username or password is wrong, the account is locked out, or it changed while signing in (auth_login_invalid_credentials). A locked account gets the same response whether the password is right or wrong, and repeated failures lock it temporarily and email its owner</response>
    [RequestScope(RequestScopeKind.Public)]
    [HttpPost("login")]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    [ProducesResponseType(typeof(AuthenticationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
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

        return Ok(result.Value.ToResponse(useCookies));
    }

    /// <summary>
    /// Refreshes the authentication tokens using a refresh token.
    /// </summary>
    /// <remarks>
    /// Mobile and API clients pass the refresh token in the request body, which takes precedence over the cookie.
    /// Without a body token the refresh token cookie is used, and the request is handled in cookie mode whatever
    /// useCookies says. In cookie mode (useCookies=true or a cookie-sourced token) the new tokens are set only as
    /// HttpOnly cookies, the body carries empty token strings, and a failed refresh clears the authentication
    /// cookies.
    /// </remarks>
    /// <response code="200">Returns a new access and refresh token pair: in the body for a body token without useCookies, otherwise only as HttpOnly cookies with empty token strings in the body. The presented refresh token is used up, but presenting it again within the short reuse grace period (a concurrent refresh, such as from two tabs) also returns a new pair</response>
    /// <response code="400">If validation fails (validation_failed)</response>
    /// <response code="401">If no refresh token was sent in the body or the cookie (auth_token_missing), the refresh token is unknown (auth_token_not_found), revoked (auth_token_invalidated) or expired (auth_token_expired), a used refresh token was presented again after the reuse grace period or too many times within it, which revokes every session of the user (auth_token_reused), or its user no longer exists (auth_token_user_not_found)</response>
    [RequestScope(RequestScopeKind.Public)]
    [HttpPost("refresh")]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    [ProducesResponseType(typeof(AuthenticationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<AuthenticationResponse>> Refresh(
        [FromBody] RefreshRequest? request,
        [FromQuery] bool useCookies = false,
        CancellationToken cancellationToken = default)
    {
        var refreshToken = request?.RefreshToken;
        if (string.IsNullOrEmpty(refreshToken)
            && Request.Cookies.TryGetValue(CookieNames.RefreshToken, out var cookieToken))
        {
            // A token that came from the HttpOnly cookie must go back the same way: never echo the rotated
            // pair into a script-readable body, and clear the cookies when the refresh fails.
            refreshToken = cookieToken;
            useCookies = true;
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

        return Ok(result.Value.ToResponse(useCookies));
    }

    /// <summary>
    /// Logs out the current user.
    /// </summary>
    /// <remarks>
    /// Revokes every session of the user and clears the authentication cookies. A valid access token identifies the
    /// user. Without one, for example after it expired, the refresh token does: it is read from the request body, or
    /// from the cookie for web clients.
    /// </remarks>
    /// <response code="204">Signed out: every refresh token of the user is revoked and the authentication cookies are cleared</response>
    /// <response code="400">If validation fails (validation_failed)</response>
    /// <response code="401">If there is neither a valid access token nor a valid refresh token (auth_not_authenticated); the authentication cookies are cleared anyway</response>
    [RequestScope(RequestScopeKind.Public)]
    [HttpPost("logout")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult> Logout([FromBody] LogoutRequest? request, CancellationToken cancellationToken)
    {
        var refreshToken = request?.RefreshToken;
        if (string.IsNullOrEmpty(refreshToken))
        {
            Request.Cookies.TryGetValue(CookieNames.RefreshToken, out refreshToken);
        }

        var result = await authenticationService.Logout(refreshToken, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>
    /// Registers a new user account.
    /// </summary>
    /// <remarks>
    /// The answer does not tell whether the email is already used, to prevent user enumeration.
    /// An email that already has an account gets the same 201 with an ID that belongs to nobody: the existing account
    /// does not change and its owner is emailed. Phone numbers are not unique.
    /// </remarks>
    /// <response code="201">Registration accepted: the body carries the new user's ID (see the description for an email that is already used). No Location header is sent, because the account has no anonymously readable endpoint: sign in and use GET /api/users/me</response>
    /// <response code="400">If validation fails (validation_failed), the CAPTCHA token is rejected (auth_captcha_invalid), the account cannot be created (auth_registration_invalid), or initial workspace enrollment failed, in which case no account is created (auth_register_role_assign_failed)</response>
    [RequestScope(RequestScopeKind.Public)]
    [HttpPost("register")]
    [EnableRateLimiting(RateLimitPolicies.Registration)]
    [ProducesResponseType(typeof(RegisterResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<RegisterResponse>> Register([FromBody] RegisterRequest request, CancellationToken cancellationToken)
    {
        if (!await captchaService.ValidateTokenAsync(request.CaptchaToken, cancellationToken))
        {
            return ProblemFactory.Create(ErrorMessages.Auth.CaptchaInvalid, ErrorType.Validation);
        }

        var result = await ResponseTimeFloor.RunAsync(timeProvider,
            () => authenticationService.Register(request.ToRegisterInput(), cancellationToken));

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        var response = new RegisterResponse { Id = result.Value };
        return StatusCode(StatusCodes.Status201Created, response);
    }
}
