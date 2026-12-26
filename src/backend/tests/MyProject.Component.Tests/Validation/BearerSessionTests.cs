using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using MyProject.Application.Cookies.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Validation;

/// <summary>Exercise the registered JWT handler and its inbound claim mapping with real signed tokens.</summary>
public sealed class BearerSessionTests
{
    private const string SigningKey = "ThisIsATestSigningKeyThatIsAtLeast64CharactersLongForTestFixtures!";

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SignedToken_PreservesSessionAndRejectsRotatedStamp(bool useCookie)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var services = CreateServices(database);
        var user = new ApplicationUser { UserName = "member", SecurityStamp = "original" };
        var sessionId = Guid.NewGuid();
        var token = await IssueAsync(services, user, sessionId);

        var authenticated = await AuthenticateAsync(services, token, useCookie);

        Assert.True(authenticated.Succeeded, authenticated.Failure?.Message);
        Assert.Equal(user.Id.ToString(), authenticated.Principal.FindFirstValue(ClaimTypes.NameIdentifier));
        var session = Assert.Single(authenticated.Principal.Claims, c =>
            c.Type is JwtRegisteredClaimNames.Sid or ClaimTypes.Sid);
        Assert.Equal(sessionId.ToString(), session.Value);
        Assert.Equal(JwtRegisteredClaimNames.Sid, session.Type);

        await using var writer = database.CreateContext();
        await writer.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, "rotated"));
        var revoked = await AuthenticateAsync(services, token, useCookie);
        Assert.False(revoked.Succeeded);
        Assert.Null(revoked.Principal);
    }

    [PostgresFact]
    public async Task LegacyToken_WithoutSessionIsRejected()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var services = CreateServices(database);
        var user = new ApplicationUser { UserName = "legacy", SecurityStamp = "original" };
        var token = await IssueAsync(services, user, null);

        var result = await AuthenticateAsync(services, token, useCookie: false);

        Assert.False(result.Succeeded);
        Assert.Null(result.Principal);
        Assert.Equal(InvalidSession, result.Failure?.Message);
    }

    private const string OtherId = "103b3b0f-6936-4185-8e17-d94ffc5409c9";
    private const string InvalidSession = "Invalid or ambiguous session identifier.";
    private const string InvalidAccount = "Invalid or ambiguous user identifier.";
    private const string InvalidStamp = "Missing or ambiguous security stamp claim.";

    [PostgresTheory]
    [InlineData("sid", "", false, InvalidSession)]
    [InlineData("sid", "not-a-guid", false, InvalidSession)]
    [InlineData("sid", "00000000-0000-0000-0000-000000000000", false, InvalidSession)]
    [InlineData("sid", " " + OtherId, false, InvalidSession)]
    [InlineData("sid", "103B3B0F-6936-4185-8E17-D94FFC5409C9", false, InvalidSession)]
    [InlineData("SID", OtherId, false, InvalidSession)]
    [InlineData(ClaimTypes.Sid, OtherId, false, InvalidSession)]
    [InlineData("sid", OtherId, true, InvalidSession)]
    [InlineData(ClaimTypes.NameIdentifier, OtherId, true, InvalidAccount)]
    [InlineData("nameid", OtherId, true, InvalidAccount)]
    [InlineData("security_stamp", "second-stamp", true, InvalidStamp)]
    [InlineData("SECURITY_STAMP", "second-stamp", true, InvalidStamp)]
    public async Task SignedToken_InvalidOrAmbiguousClaims_FailAuthentication(
        string type, string value, bool includeSession, string expectedFailure)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var services = CreateServices(database);
        var user = new ApplicationUser { UserName = "member", SecurityStamp = "original" };
        var original = await IssueAsync(services, user, includeSession ? Guid.NewGuid() : null);
        var handler = new JwtSecurityTokenHandler();
        var token = handler.ReadJwtToken(original);
        token.Payload.AddClaim(new Claim(type, value));
        var signed = Sign(token.Payload);

        var result = await AuthenticateAsync(services, signed, useCookie: false);

        Assert.False(result.Succeeded);
        Assert.Null(result.Principal);
        Assert.Equal(expectedFailure, result.Failure?.Message);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignedToken_FamilyDeadlinePassed_RejectsEvenWithinConfiguredLifetime(bool useCookie)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var services = CreateServices(database);
        var user = new ApplicationUser { UserName = "member", SecurityStamp = "original" };
        var now = TimeProvider.System.GetUtcNow();
        var window = Assert.IsType<AccessTokenWindow>(AccessTokenWindow.TryCreate(
            now.AddMinutes(-2), TimeSpan.FromMinutes(10), now.AddMinutes(-1).UtcDateTime));
        var token = await IssueAsync(services, user, Guid.NewGuid(), window);

        var result = await AuthenticateAsync(services, token, useCookie);

        Assert.False(result.Succeeded);
        Assert.Null(result.Principal);
        Assert.IsType<SecurityTokenExpiredException>(result.Failure);
    }

    [PostgresTheory]
    [InlineData("missing")]
    [InlineData("wrong-account")]
    [InlineData("revoked")]
    [InlineData("expired")]
    public async Task WarmReplicas_RejectInvalidSessionDespiteUnchangedStamp(string change)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var first = CreateServices(database);
        await using var second = CreateServices(database);
        var user = new ApplicationUser { UserName = "member", SecurityStamp = "original" };
        var id = Guid.NewGuid();
        var token = await IssueAsync(first, user, id);
        Assert.True((await AuthenticateAsync(first, token, useCookie: false)).Succeeded);
        Assert.True((await AuthenticateAsync(second, token, useCookie: true)).Succeeded);

        await using var writer = database.CreateContext();
        var target = writer.Set<UserSession>().Where(s => s.Id == id);
        var now = TimeProvider.System.GetUtcNow().UtcDateTime;
        switch (change)
        {
            case "missing":
                await target.ExecuteDeleteAsync();
                break;
            case "wrong-account":
                var other = new ApplicationUser { UserName = "other", SecurityStamp = "original" };
                writer.Users.Add(other);
                await writer.SaveChangesAsync();
                await target.ExecuteUpdateAsync(s => s.SetProperty(x => x.UserId, other.Id));
                break;
            case "revoked":
                await target.ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now));
                break;
            case "expired":
                await target.ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAt, now));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change));
        }

        Assert.False((await AuthenticateAsync(first, token, useCookie: false)).Succeeded);
        Assert.False((await AuthenticateAsync(second, token, useCookie: true)).Succeeded);
    }

    private static string Sign(JwtPayload payload)
    {
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)),
            SecurityAlgorithms.HmacSha256);
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(new JwtHeader(credentials), payload));
    }

    private static ServiceProvider CreateServices(IdentityPostgresDatabase database)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authentication:Jwt:Key"] = SigningKey,
            ["Authentication:Jwt:Issuer"] = "test-issuer",
            ["Authentication:Jwt:Audience"] = "test-audience"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(TimeProvider.System);
        services.AddScoped(_ => database.CreateContext());
        services.AddScoped<IRoleAuthorityResolver, RoleAuthorityResolver>();
        services.AddIdentity<MyProjectDbContext>(configuration);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task<string> IssueAsync(IServiceProvider services, ApplicationUser user, Guid? sessionId,
        AccessTokenWindow? window = null)
    {
        var now = TimeProvider.System.GetUtcNow();
        window ??= AccessTokenWindow.TryCreate(now, TimeSpan.FromMinutes(10), now.AddDays(1).UtcDateTime);
        Assert.NotNull(window);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MyProjectDbContext>();
        var id = sessionId ?? Guid.NewGuid();
        db.Users.Add(user);
        db.Add(new UserSession
        {
            Id = id,
            UserId = user.Id,
            CreatedAt = now.AddMinutes(-5).UtcDateTime,
            ExpiresAt = now.AddDays(1).UtcDateTime,
            IsPersistent = false
        });
        await db.SaveChangesAsync();
        var signed = await scope.ServiceProvider.GetRequiredService<ITokenProvider>().GenerateAccessToken(user, id, window.Value);
        if (sessionId.HasValue)
        {
            return signed;
        }

        // Recreate a pre-upgrade token without asking the production issuer to mint an unbound token.
        var payload = new JwtSecurityTokenHandler().ReadJwtToken(signed).Payload;
        payload.Remove(JwtRegisteredClaimNames.Sid);
        return Sign(payload);
    }

    private static async Task<AuthenticateResult> AuthenticateAsync(IServiceProvider services, string token, bool useCookie)
    {
        await using var scope = services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        if (useCookie)
        {
            context.Request.Headers.Cookie = $"{CookieNames.AccessToken}={token}";
        }
        else
        {
            context.Request.Headers.Authorization = $"Bearer {token}";
        }

        return await context.AuthenticateAsync();
    }
}
