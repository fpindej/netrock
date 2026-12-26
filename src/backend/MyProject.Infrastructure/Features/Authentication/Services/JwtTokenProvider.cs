using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Identity.Services;

namespace MyProject.Infrastructure.Features.Authentication.Services;

/// <summary>
/// HMAC-SHA256 JWT implementation of <see cref="ITokenProvider"/>.
/// </summary>
internal class JwtTokenProvider(
    IRoleAuthorityResolver roleAuthorityResolver,
    IOptions<AuthenticationOptions> authenticationOptions) : ITokenProvider
{
    private readonly AuthenticationOptions.JwtOptions _jwtOptions = authenticationOptions.Value.Jwt;

    /// <inheritdoc />
    public async Task<string> GenerateAccessToken(ApplicationUser user, Guid? sessionId, AccessTokenWindow window)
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

        if (sessionId is { } id)
        {
            claims.Add(new Claim(JwtRegisteredClaimNames.Sid, id.ToString()));
        }

        if (string.IsNullOrEmpty(user.SecurityStamp))
        {
            // Identity always assigns a security stamp on user creation; a missing stamp is a broken
            // account state. Tokens without the stamp claim are rejected at validation, so refuse to
            // issue one rather than silently omitting the claim.
            throw new InvalidOperationException($"User '{user.Id}' has no security stamp; cannot issue an access token.");
        }

        claims.Add(new Claim(_jwtOptions.SecurityStampClaimType, HashHelper.Sha256(user.SecurityStamp)));

        // The current single-installation token carries the user's full authority. At cutover,
        // workspace grants must be resolved from membership on each explicitly scoped request.
        // Access and refresh tokens stay independent of the workspace selected in each tab.
        // A platform-operator role yields a single wildcard permission claim instead of
        // per-permission claims, keeping the token constant-size and never stale when permissions
        // are added. Other roles contribute only the permissions their scope allows.
        var authority = await roleAuthorityResolver.ResolveAsync(user.Id, TenantScope.SingleTenant);
        claims.AddRange(authority.RoleNames.Select(role => new Claim(ClaimTypes.Role, role)));
        claims.AddRange(authority.Permissions.Select(p => new Claim(AppPermissions.ClaimType, p)));

        var token = new JwtSecurityToken(
            _jwtOptions.Issuer,
            _jwtOptions.Audience,
            claims,
            notBefore: window.IssuedAt.UtcDateTime,
            expires: window.ExpiresAt.UtcDateTime,
            signingCredentials: credentials
        );

        return new JwtSecurityTokenHandler().WriteToken(token);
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
