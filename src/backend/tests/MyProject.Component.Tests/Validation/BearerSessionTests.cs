using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using MyProject.Application.Cookies.Constants;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy;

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
    [InlineData("SID", OtherId, true, InvalidSession)]
    [InlineData(ClaimTypes.Sid, OtherId, true, InvalidSession)]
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

    public static TheoryData<RequestScopeKind?> AllScopes => new()
    {
        RequestScopeKind.Public, RequestScopeKind.Account, RequestScopeKind.Platform, RequestScopeKind.Legacy,
        RequestScopeKind.Workspace, null
    };

    [PostgresTheory]
    [MemberData(nameof(AllScopes))]
    public async Task SignedToken_StaleAuthorityClaims_AreDroppedUnderEveryScope(RequestScopeKind? kind)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var services = CreateServices(database);
        var user = new ApplicationUser { UserName = "member", Email = "member@example.com", SecurityStamp = "original" };
        var sessionId = Guid.NewGuid();
        var payload = new JwtSecurityTokenHandler().ReadJwtToken(await IssueAsync(services, user, sessionId)).Payload;
        // A pre-upgrade token with combined authority, plus every spelling an inbound map or case variant could produce.
        payload.AddClaim(new Claim("role", AppRoles.Superuser));
        payload.AddClaim(new Claim("roles", AppRoles.Admin));
        payload.AddClaim(new Claim(ClaimTypes.Role, AppRoles.Admin));
        payload.AddClaim(new Claim(AppPermissions.ClaimType, AppPermissions.Wildcard));
        payload.AddClaim(new Claim(AppPermissions.ClaimType, AppPermissions.Jobs.Manage));
        payload.AddClaim(new Claim("Permission", AppPermissions.Users.Manage));

        var result = await AuthenticateAsync(services, Sign(payload), useCookie: kind is null, kind);

        Assert.True(result.Succeeded, result.Failure?.Message);
        var principal = result.Principal;
        Assert.Equal(
            [ClaimTypes.Email, ClaimTypes.Name, ClaimTypes.NameIdentifier, JwtRegisteredClaimNames.Jti, "security_stamp",
                JwtRegisteredClaimNames.Sid],
            principal.Claims.Select(c => c.Type).Order(StringComparer.Ordinal));
        Assert.Equal(user.Id.ToString(), principal.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.Equal("member", principal.Identity?.Name);
        Assert.Equal("member@example.com", principal.FindFirstValue(ClaimTypes.Email));
        Assert.True(principal.Identity?.IsAuthenticated);
        Assert.False(PermissionEvaluator.HasPermission(principal, AppPermissions.Jobs.Manage));
        Assert.False(principal.IsInRole(AppRoles.Superuser));
    }

    [PostgresFact]
    public async Task SignedToken_LiveRoles_AreRestoredPerScopeAndFollowCommittedChanges()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var services = CreateServices(database);
        var user = new ApplicationUser { UserName = "operator", SecurityStamp = "original" };
        var token = await IssueAsync(services, user, Guid.NewGuid());
        var operatorRole = new ApplicationRole
        {
            Id = Guid.NewGuid(),
            Name = "Operator",
            NormalizedName = "OPERATOR",
            Scope = RoleScope.Platform,
            GrantsAllPermissions = true
        };
        var tenantRole = new ApplicationRole
        {
            Id = Guid.NewGuid(),
            Name = "Support",
            NormalizedName = "SUPPORT",
            Scope = RoleScope.Tenant
        };
        await using (var writer = database.CreateContext())
        {
            writer.Roles.AddRange(operatorRole, tenantRole);
            writer.RoleClaims.Add(new IdentityRoleClaim<Guid>
            {
                RoleId = tenantRole.Id,
                ClaimType = AppPermissions.ClaimType,
                ClaimValue = AppPermissions.Users.View
            });
            writer.UserRoles.AddRange(
                new IdentityUserRole<Guid> { UserId = user.Id, RoleId = operatorRole.Id },
                new IdentityUserRole<Guid> { UserId = user.Id, RoleId = tenantRole.Id });
            await writer.SaveChangesAsync();
        }

        // The same token, granted nothing at issue, gains only what each scope reads from the database.
        var platform = (await AuthenticateAsync(services, token, useCookie: false, RequestScopeKind.Platform)).Principal!;
        Assert.Equal(["Operator"], Values(platform, ClaimTypes.Role));
        Assert.Equal(AppPermissions.Platform.Order(StringComparer.Ordinal), Values(platform, AppPermissions.ClaimType));
        Assert.True(PermissionEvaluator.HasPermission(platform, AppPermissions.Jobs.Manage));
        Assert.False(PermissionEvaluator.HasPermission(platform, AppPermissions.Users.View));

        var legacy = (await AuthenticateAsync(services, token, useCookie: true, RequestScopeKind.Legacy)).Principal!;
        Assert.Equal(["Operator", "Support"], Values(legacy, ClaimTypes.Role));
        Assert.Equal([AppPermissions.Wildcard], Values(legacy, AppPermissions.ClaimType));

        // Revoking the operator role takes effect on the next request with the unchanged token.
        await using (var writer = database.CreateContext())
        {
            await writer.UserRoles.Where(r => r.RoleId == operatorRole.Id).ExecuteDeleteAsync();
        }

        platform = (await AuthenticateAsync(services, token, useCookie: false, RequestScopeKind.Platform)).Principal!;
        Assert.Empty(Values(platform, ClaimTypes.Role));
        Assert.Empty(Values(platform, AppPermissions.ClaimType));
        Assert.False(PermissionEvaluator.HasPermission(platform, AppPermissions.Jobs.View));
        legacy = (await AuthenticateAsync(services, token, useCookie: false, RequestScopeKind.Legacy)).Principal!;
        Assert.Equal(["Support"], Values(legacy, ClaimTypes.Role));
        Assert.Equal([AppPermissions.Users.View], Values(legacy, AppPermissions.ClaimType));
    }

    [PostgresTheory]
    [InlineData(RequestScopeKind.Public, 0)]
    [InlineData(RequestScopeKind.Account, 0)]
    [InlineData(RequestScopeKind.Workspace, 0)]
    [InlineData(null, 0)]
    [InlineData(RequestScopeKind.Legacy, 1)]
    [InlineData(RequestScopeKind.Platform, 1)]
    public async Task SignedToken_ReadsRolesOnlyForLegacyAndPlatformRequests(RequestScopeKind? kind, int expected)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var counter = new CountingResolver();
        await using var services = CreateServices(database, counter);
        var token = await IssueAsync(services, new ApplicationUser { UserName = "member", SecurityStamp = "original" },
            Guid.NewGuid());

        Assert.True((await AuthenticateAsync(services, token, useCookie: false, kind)).Succeeded);

        Assert.Equal(expected, counter.Calls);
    }

    [PostgresFact]
    public async Task SignedToken_DuplicateScopeClassification_RestoresNoAuthority()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var counter = new CountingResolver();
        await using var services = CreateServices(database, counter);
        var token = await IssueAsync(services, new ApplicationUser { UserName = "member", SecurityStamp = "original" },
            Guid.NewGuid());
        var endpoint = new Endpoint(null, new EndpointMetadataCollection(
            new RequestScopeAttribute(RequestScopeKind.Legacy), new RequestScopeAttribute(RequestScopeKind.Platform)), "ambiguous");

        var result = await AuthenticateAsync(services, token, useCookie: false, endpoint: endpoint);

        Assert.True(result.Succeeded);
        Assert.Equal(0, counter.Calls);
        Assert.DoesNotContain(result.Principal.Claims, c => c.Type is ClaimTypes.Role or AppPermissions.ClaimType);
    }

    private static string[] Values(ClaimsPrincipal principal, string type) =>
        principal.Claims.Where(c => c.Type == type).Select(c => c.Value).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Counts resolutions across scopes and delegates to the real resolver.</summary>
    private sealed class CountingResolver
    {
        public int Calls;
    }

    private sealed class CountingRoleAuthorityResolver(RoleAuthorityResolver inner, CountingResolver counter)
        : IRoleAuthorityResolver
    {
        public Task<UserAuthority> ResolveAsync(Guid userId, TenantScope scope, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref counter.Calls);
            return inner.ResolveAsync(userId, scope, cancellationToken);
        }

        public Task<UserAuthority> ResolvePlatformAsync(Guid userId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref counter.Calls);
            return inner.ResolvePlatformAsync(userId, cancellationToken);
        }
    }

    private static string Sign(JwtPayload payload)
    {
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)),
            SecurityAlgorithms.HmacSha256);
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(new JwtHeader(credentials), payload));
    }

    private static ServiceProvider CreateServices(IdentityPostgresDatabase database, CountingResolver? counter = null)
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
        if (counter is null)
        {
            services.AddScoped<IRoleAuthorityResolver, RoleAuthorityResolver>();
        }
        else
        {
            services.AddScoped<IRoleAuthorityResolver>(provider => new CountingRoleAuthorityResolver(
                new RoleAuthorityResolver(provider.GetRequiredService<MyProjectDbContext>()), counter));
        }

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

    private static async Task<AuthenticateResult> AuthenticateAsync(IServiceProvider services, string token, bool useCookie,
        RequestScopeKind? kind = null, Endpoint? endpoint = null)
    {
        await using var scope = services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        // Routing runs before authentication, so the endpoint's scope classification is already known.
        context.SetEndpoint(endpoint ?? (kind is { } declared
            ? new Endpoint(null, new EndpointMetadataCollection(new RequestScopeAttribute(declared)), "probe")
            : null));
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
