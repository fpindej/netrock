using System.IdentityModel.Tokens.Jwt;
using Microsoft.Extensions.Options;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;

namespace MyProject.Component.Tests.Services;

public class JwtTokenProviderTests
{
    private static readonly DateTimeOffset IssuedAt = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly AccessTokenWindow Window = Assert.IsType<AccessTokenWindow>(
        AccessTokenWindow.TryCreate(IssuedAt, TimeSpan.FromMinutes(10), IssuedAt.AddDays(1).UtcDateTime));

    private readonly JwtTokenProvider _sut;

    public JwtTokenProviderTests()
    {
        var authOptions = Options.Create(new AuthenticationOptions
        {
            Jwt = new AuthenticationOptions.JwtOptions
            {
                Key = "ThisIsATestSigningKeyThatIsAtLeast64CharactersLongForTestFixtures!",
                Issuer = "test-issuer",
                Audience = "test-audience"
            }
        });

        _sut = new JwtTokenProvider(authOptions);
    }

    [Fact]
    public async Task GenerateAccessToken_IncludesSessionAndStamp()
    {
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = "test@example.com",
            SecurityStamp = "stamp-value"
        };

        var id = Guid.NewGuid();
        var token = await _sut.GenerateAccessToken(user, id, Window);

        var parsed = new JwtSecurityTokenHandler().ReadJwtToken(token);
        Assert.Equal(id.ToString(), Assert.Single(parsed.Claims, c => c.Type == JwtRegisteredClaimNames.Sid).Value);
        var stampClaim = Assert.Single(parsed.Claims, c => c.Type == "security_stamp");
        Assert.Equal(HashHelper.Sha256("stamp-value"), stampClaim.Value);
    }

    [Fact]
    public async Task GenerateAccessToken_CarriesOnlyAccountAndSessionClaims()
    {
        // Authority is restored per request from the database, so the token never carries roles,
        // permissions or the operator wildcard, whatever the account holds.
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = "operator",
            Email = "operator@example.com",
            SecurityStamp = "stamp-value"
        };

        var parsed = new JwtSecurityTokenHandler().ReadJwtToken(await _sut.GenerateAccessToken(user, Guid.NewGuid(), Window));

        Assert.Equal(
            ["aud", "email", "exp", "iss", "jti", "nbf", "security_stamp", "sid", "sub", "unique_name"],
            parsed.Claims.Select(c => c.Type).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task GenerateAccessToken_MissingSecurityStamp_Throws(string? securityStamp)
    {
        // A user without a security stamp is a broken account state; issuing a token without the
        // stamp claim would be rejected at validation, so token issuance must fail loudly instead.
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = "test@example.com",
            SecurityStamp = securityStamp
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.GenerateAccessToken(user, Guid.NewGuid(), Window));
    }

    [Fact]
    public async Task GenerateAccessToken_EmptySessionId_IsRejected()
    {
        var user = new ApplicationUser { Id = Guid.NewGuid(), SecurityStamp = "original" };
        await Assert.ThrowsAsync<ArgumentException>(() => _sut.GenerateAccessToken(user, Guid.Empty, Window));
    }

    [Theory]
    [InlineData(0, 600_000)]
    [InlineData(400, 300_000)]
    [InlineData(999, 1_000)]
    public async Task GenerateAccessToken_WritesWindowAsWholeSecondNbfAndExp(int issuedMs, int expiresMs)
    {
        var user = new ApplicationUser { Id = Guid.NewGuid(), SecurityStamp = "original" };
        var window = Assert.IsType<AccessTokenWindow>(AccessTokenWindow.TryCreate(
            IssuedAt.AddMilliseconds(issuedMs), TimeSpan.FromHours(1), IssuedAt.AddMilliseconds(expiresMs).UtcDateTime));

        var token = new JwtSecurityTokenHandler().ReadJwtToken(await _sut.GenerateAccessToken(user, Guid.NewGuid(), window));

        Assert.Equal(IssuedAt.UtcDateTime, token.ValidFrom);
        Assert.Equal(window.ExpiresAt.UtcDateTime, token.ValidTo);
    }

    [Fact]
    public async Task GenerateAccessToken_DefaultWindow_IsRejected()
    {
        var user = new ApplicationUser { Id = Guid.NewGuid(), SecurityStamp = "original" };
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _sut.GenerateAccessToken(user, Guid.NewGuid(), default));
    }
}
