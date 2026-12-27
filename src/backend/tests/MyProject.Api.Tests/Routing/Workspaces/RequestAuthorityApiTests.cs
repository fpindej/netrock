using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Audit.Dtos;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Tenancy.Directory;
using JwtAuthenticationOptions = MyProject.Infrastructure.Features.Authentication.Options.AuthenticationOptions;

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>
/// Signed access tokens through the real pipeline: tokens carry no authority, any role or permission claim in a
/// validly signed token is discarded, and each request's authority comes from the database for the endpoint's
/// declared scope. With PostgreSQL configured, the app runs as the restricted runtime login.
/// </summary>
public sealed class RequestAuthorityApiTests : IClassFixture<WorkspaceAdmissionFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly WorkspaceAdmissionFactory _factory;

    public RequestAuthorityApiTests(WorkspaceAdmissionFactory factory)
    {
        _factory = factory;
        _factory.ResetMocks();
    }

    [Fact]
    public async Task IssuedToken_CarriesNoRolesOrPermissions_EvenForAnOperator()
    {
        var op = await _factory.CreateAccountAsync(operatorRole: true);

        var claims = new JwtSecurityTokenHandler().ReadJwtToken(op.Token).Claims.Select(c => c.Type).ToList();

        Assert.DoesNotContain(claims, type => type is "role" or "roles" or ClaimTypes.Role or AppPermissions.ClaimType);
    }

    [Fact]
    public async Task StaleAuthorityClaims_InASignedToken_NeverAuthorize()
    {
        var a = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View);
        var account = await _factory.CreateAccountAsync();
        await _factory.JoinAsync(a.TenantId, account.UserId);
        var stale = Forge(account.Token,
            new Claim("role", AppRoles.Superuser),
            new Claim(ClaimTypes.Role, AppRoles.Superuser),
            new Claim(AppPermissions.ClaimType, AppPermissions.Wildcard),
            new Claim(AppPermissions.ClaimType, AppPermissions.Jobs.View),
            new Claim(AppPermissions.ClaimType, AppPermissions.Users.View),
            new Claim(AppPermissions.ClaimType, AppPermissions.Roles.View));
        using var client = Client(stale);

        // The session is valid, so the request authenticates, but nothing the token claimed survives.
        var legacy = await client.GetFromJsonAsync<AuthorityProbe>(WorkspaceProbeController.LegacyPath, Json);
        Assert.NotNull(legacy);
        Assert.Equal(TenantScopeKind.SingleTenant, legacy.Scope);
        Assert.Empty(legacy.Roles);
        Assert.Empty(legacy.Permissions);
        Assert.Equal(new WorkspaceProbe(TenantScopeKind.Unresolved, null, false, false),
            await client.GetFromJsonAsync<WorkspaceProbe>(WorkspaceProbeController.ControlPath, Json));
        await AssertForbiddenAsync(client, WorkspaceProbeController.PlatformPath);
        await AssertForbiddenAsync(client, "/api/v1/admin/jobs");
        await AssertForbiddenAsync(client, "/api/v1/admin/users");
        await AssertForbiddenAsync(client, $"/api/v1/t/{a.TenantId}/probe/roles");
        Assert.Equal(new WorkspaceProbe(TenantScopeKind.Tenant, a.TenantId, false, false),
            await client.GetFromJsonAsync<WorkspaceProbe>($"/api/v1/t/{a.TenantId}/probe", Json));
    }

    [Fact]
    public async Task LiveOperatorRole_DoesPlatformWork_WithOnlyPlatformPermissionsByName()
    {
        var op = await _factory.CreateAccountAsync(operatorRole: true);
        await GrantTenantRoleAsync(op.UserId, AppPermissions.Users.View);
        using var client = Client(op.Token);

        var platform = await client.GetFromJsonAsync<AuthorityProbe>(WorkspaceProbeController.PlatformPath, Json);
        Assert.NotNull(platform);
        Assert.Equal(TenantScopeKind.Unresolved, platform.Scope);
        Assert.Single(platform.Roles, role => role.StartsWith("Operator-", StringComparison.Ordinal));
        Assert.Equal(AppPermissions.Platform.Order(StringComparer.Ordinal), platform.Permissions);

        // Legacy operations keep the combined authority, wildcard included, until they are removed.
        var legacy = await client.GetFromJsonAsync<AuthorityProbe>(WorkspaceProbeController.LegacyPath, Json);
        Assert.NotNull(legacy);
        Assert.Equal(2, legacy.Roles.Length);
        Assert.Equal([AppPermissions.Wildcard], legacy.Permissions);
    }

    [Fact]
    public async Task CustomPlatformRole_AuthorizesItsPlatformPermission_AndTenantRolesStayOffPlatformRoutes()
    {
        var (userId, _, token) = await _factory.CreateAccountWithGrantsAsync(
            AppPermissions.Users.View, AppPermissions.PlatformUsers.View, AppPermissions.PlatformRoles.View);
        using var client = Client(token);
        await AssertForbiddenAsync(client, WorkspaceProbeController.PlatformPath);
        var legacy = await client.GetFromJsonAsync<AuthorityProbe>(WorkspaceProbeController.LegacyPath, Json);
        Assert.NotNull(legacy);
        Assert.Equal([AppPermissions.Users.View], legacy.Permissions);
        await AssertForbiddenAsync(client, "/api/v1/admin/users");
        await AssertForbiddenAsync(client, "/api/v1/admin/roles");

        // Granted after the token was issued: the same token authorizes on the next request.
        var roleId = Guid.NewGuid();
        var name = $"Diagnostics-{roleId:N}";
        await _factory.WriteAsync(db =>
        {
            db.Add(new ApplicationRole { Id = roleId, Name = name, NormalizedName = name.ToUpperInvariant(), Scope = RoleScope.Platform });
            db.AddRange(
                new IdentityRoleClaim<Guid> { RoleId = roleId, ClaimType = AppPermissions.ClaimType, ClaimValue = AppPermissions.Jobs.View },
                new IdentityRoleClaim<Guid> { RoleId = roleId, ClaimType = AppPermissions.ClaimType, ClaimValue = AppPermissions.Users.ViewPii });
            db.Add(new IdentityUserRole<Guid> { UserId = userId, RoleId = roleId });
        });

        var platform = await client.GetFromJsonAsync<AuthorityProbe>(WorkspaceProbeController.PlatformPath, Json);
        Assert.NotNull(platform);
        Assert.Equal([name], platform.Roles);
        Assert.Equal([AppPermissions.Jobs.View], platform.Permissions);

        // Revoked: the unchanged token loses platform access at once.
        await _factory.WriteAsync(db => db.Remove(db.Set<IdentityUserRole<Guid>>().Single(r => r.RoleId == roleId)));
        await AssertForbiddenAsync(client, WorkspaceProbeController.PlatformPath);
    }

    [Fact]
    public async Task PlatformAuditSearch_UsesPlatformPiiGrantForOperator()
    {
        const string reason = """{"reason":"contact john.doe@corp.com"}""";
        _factory.AuditService.ListAuditEventsAsync(Arg.Any<AuditEventFilterInput>(), Arg.Any<CancellationToken>())
            .Returns(new AuditEventListOutput(
                [new AuditEventOutput(Guid.NewGuid(), Guid.NewGuid(), AuditActions.AdminDisableTwoFactor, AuditTargetTypes.User,
                    Guid.NewGuid(), reason, DateTime.UtcNow)], 1, 1, 10));
        var op = await _factory.CreateAccountAsync(operatorRole: true);
        using var client = Client(op.Token);

        var body = await client.GetFromJsonAsync<JsonElement>("/api/v1/admin/audit", Json);

        var item = Assert.Single(body.GetProperty("items").EnumerateArray());
        Assert.Equal(AuditActions.AdminDisableTwoFactor, item.GetProperty("action").GetString());
        Assert.Contains("john.doe@corp.com", item.GetProperty("metadata").ToString());
    }

    private async Task GrantTenantRoleAsync(Guid userId, string permission)
    {
        var roleId = Guid.NewGuid();
        var name = $"Grants-{roleId:N}";
        await _factory.WriteAsync(db =>
        {
            db.Add(new ApplicationRole { Id = roleId, Name = name, NormalizedName = name.ToUpperInvariant(), Scope = RoleScope.Tenant });
            db.Add(new IdentityRoleClaim<Guid> { RoleId = roleId, ClaimType = AppPermissions.ClaimType, ClaimValue = permission });
            db.Add(new IdentityUserRole<Guid> { UserId = userId, RoleId = roleId });
        });
    }

    /// <summary>Re-signs a genuine token with extra claims, as a pre-upgrade token or a compromised issuer would carry.</summary>
    private string Forge(string token, params Claim[] extra)
    {
        var key = _factory.Services.GetRequiredService<IOptions<JwtAuthenticationOptions>>().Value.Jwt.Key;
        var payload = new JwtSecurityTokenHandler().ReadJwtToken(token).Payload;
        foreach (var claim in extra)
        {
            payload.AddClaim(claim);
        }

        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256);
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(new JwtHeader(credentials), payload));
    }

    private static async Task AssertForbiddenAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private HttpClient Client(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }
}
