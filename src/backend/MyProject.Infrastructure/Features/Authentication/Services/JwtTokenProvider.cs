using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;

namespace MyProject.Infrastructure.Features.Authentication.Services;

/// <summary>
/// HMAC-SHA256 JWT implementation of <see cref="ITokenProvider"/>. The token identifies the account and
/// session only: it carries no role, permission or wildcard claim. Authentication rebuilds each request's
/// authority from the database for the endpoint's declared scope (<c>RequestAuthority</c>).
/// </summary>
internal class JwtTokenProvider(IOptions<AuthenticationOptions> authenticationOptions) : ITokenProvider
{
    private readonly AuthenticationOptions.JwtOptions _jwtOptions = authenticationOptions.Value.Jwt;

    /// <inheritdoc />
    public Task<string> GenerateAccessToken(ApplicationUser user, Guid sessionId, AccessTokenWindow window)
    {
        // JWT dates are whole seconds. A token whose exp is not after its nbf second is dead on arrival.
        if (window.ExpiresAt.ToUnixTimeSeconds() <= window.IssuedAt.ToUnixTimeSeconds())
        {
            throw new ArgumentOutOfRangeException(nameof(window), "The access token must expire after the second it is issued in.");
        }

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_jwtOptions.Key));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.UniqueName, user.UserName ?? string.Empty),
            new(JwtRegisteredClaimNames.Email, user.Email ?? string.Empty),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };

        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("Session ID cannot be empty.", nameof(sessionId));
        }

        claims.Add(new Claim(JwtRegisteredClaimNames.Sid, sessionId.ToString()));

        if (string.IsNullOrEmpty(user.SecurityStamp))
        {
            // Identity always assigns a security stamp on user creation; a missing stamp is a broken
            // account state. Tokens without the stamp claim are rejected at validation, so refuse to
            // issue one rather than silently omitting the claim.
            throw new InvalidOperationException($"User '{user.Id}' has no security stamp; cannot issue an access token.");
        }

        claims.Add(new Claim(_jwtOptions.SecurityStampClaimType, HashHelper.Sha256(user.SecurityStamp)));

        var token = new JwtSecurityToken(
            _jwtOptions.Issuer,
            _jwtOptions.Audience,
            claims,
            notBefore: window.IssuedAt.UtcDateTime,
            expires: window.ExpiresAt.UtcDateTime,
            signingCredentials: credentials
        );

        return Task.FromResult(new JwtSecurityTokenHandler().WriteToken(token));
    }

    /// <inheritdoc />
    public string GenerateRefreshToken()
    {
        return Convert.ToBase64String(GenerateSecureToken(32));
    }

    private static byte[] GenerateSecureToken(int length)
    {
        var randomBytes = new byte[length];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(randomBytes);

        return randomBytes;
    }
}
