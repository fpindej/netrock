using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Cookies.Constants;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy;
using MyProject.Infrastructure.Tenancy.Extensions;
using MyProject.WebApi.Authorization;
using MyProject.WebApi.Routing;

namespace MyProject.Api.Tests.Routing;

public sealed class RequestScopeTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public RequestScopeTests(CustomWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public void Startup_RejectsMissingAmbiguousOrInconsistentMetadata()
    {
        var account = new RequestScopeAttribute(RequestScopeKind.Account);
        var platform = new RequestScopeAttribute(RequestScopeKind.Platform);
        var auth = new AuthorizeAttribute();
        var jobs = new RequirePermissionAttribute(AppPermissions.Jobs.View);
        var users = new AuthorizeAttribute("Permission:" + AppPermissions.Users.View);

        Reject();
        Reject(new RequestScopeAttribute(default));
        Reject(account, account, auth);
        Reject(account, platform, auth);
        Reject(account);
        Reject(account, users);
        Reject(platform, new RequirePermissionAttribute("unknown.permission"));
        Reject(new RequestScopeAttribute(RequestScopeKind.Legacy), new AuthorizeAttribute { AuthenticationSchemes = "other" });
        Reject(new RequestScopeAttribute(RequestScopeKind.Public), jobs, new AllowAnonymousAttribute());
        RequestScopeValidation.Validate(new Endpoint(null, new EndpointMetadataCollection(
            new RequestScopeAttribute(RequestScopeKind.Public), auth, new AllowAnonymousAttribute()), "Public.Action"));
        Reject(platform, auth);
        Reject(platform, jobs, users);
        Reject(platform, jobs, new AllowAnonymousAttribute());
        Reject(new RequestScopeAttribute(RequestScopeKind.Legacy), new AllowAnonymousAttribute());
        Reject(new RequestScopeAttribute(RequestScopeKind.Public), auth);

        static void Reject(params object[] metadata)
        {
            var endpoint = new Endpoint(null, new EndpointMetadataCollection(metadata), "Example.Action");
            var error = Assert.Throws<InvalidOperationException>(() => RequestScopeValidation.Validate(endpoint));
            Assert.Contains("Example.Action", error.Message);
        }
    }

    [Fact]
    public async Task Startup_RejectsAmbiguousActionBeforeDatabaseInitialization()
    {
        var conflict = new ConflictingScopeConvention();
        var databaseRequested = false;
        await using var host = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.Configure<MvcOptions>(options => options.Conventions.Add(conflict));
            services.AddScoped<MyProjectDbContext>(_ =>
            {
                databaseRequested = true;
                throw new InvalidOperationException("The startup check ran too late.");
            });
        }));

        Assert.ThrowsAny<Exception>(() => host.CreateClient());
        Assert.True(conflict.Applied);
        Assert.False(databaseRequested);
    }

    private sealed class ConflictingScopeConvention : IApplicationModelConvention
    {
        public bool Applied { get; private set; }

        public void Apply(ApplicationModel model)
        {
            var action = model.Controllers.Single(c => c.ControllerName == "Auth")
                .Actions.Single(a => a.ActionName == "Login");
            action.Selectors.Single().EndpointMetadata.Add(new RequestScopeAttribute(RequestScopeKind.Account));
            Applied = true;
        }
    }

    [Fact]
    public async Task UnclassifiedRoute_CannotRunEvenIfAddedAfterStartup()
    {
        var builder = new ApplicationBuilder(_factory.Services);
        builder.UseRequestScope();
        var called = false;
        builder.Run(_ =>
        {
            called = true;
            return Task.CompletedTask;
        });
        var context = new DefaultHttpContext();
        context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/late"),
            0, EndpointMetadataCollection.Empty, "Late endpoint"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => builder.Build()(context));
        Assert.Contains("Late endpoint", error.Message);
        Assert.False(called);
    }

    [Fact]
    public void Host_ValidatesEveryRouteIncludingHealthAndDocumentation()
    {
        var endpoints = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints;
        Assert.NotEmpty(endpoints);
        Assert.All(endpoints, RequestScopeValidation.Validate);
        var routes = endpoints.OfType<RouteEndpoint>().Select(e => e.RoutePattern.RawText).ToArray();
        Assert.Contains("/health/live", routes);
        Assert.Contains(routes, r => r?.Contains("openapi", StringComparison.OrdinalIgnoreCase) == true);
        Assert.Contains(routes, r => r?.Contains("scalar", StringComparison.OrdinalIgnoreCase) == true);
    }

    [Fact]
    public void OnlyKnownMixedOperationsUseLegacyAuthority()
    {
        // Keep this list shrinking as mixed actions move to account, platform or workspace routes.
        foreach (var endpoint in _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints)
        {
            if (endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is not { } action)
            {
                continue;
            }

            var legacy = action.ControllerName switch
            {
                "Admin" or "AssistantHistory" or "AssistantTools" => true,
                "Assistant" => action.ActionName is "GetStatus" or "AskForHelp",
                "AssistantPersonalKeys" => action.ActionName == "SavePersonalKey",
                "AssistantSettings" => action.ActionName == "TestAssistantConnection",
                "Users" => action.ActionName is "GetCurrentUser" or "UpdateCurrentUser" or "UploadAvatar"
                    or "RemoveAvatar" or "GetAvatar",
                _ => false
            };
            Assert.Equal(legacy, RequestScopeAttribute.Require(endpoint) == RequestScopeKind.Legacy);
        }
    }

    [Theory]
    [InlineData("GET", "/health/live", 200)]
    [InlineData("GET", "/openapi/v1.json", 200)]
    [InlineData("GET", "/unknown-resource", 404)]
    [InlineData("PUT", "/api/auth/login", 405)]
    [InlineData("GET", "/", 302)]
    public async Task RoutingOutcomesArePreserved(string method, string path, int status)
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await client.SendAsync(request);
        Assert.Equal(status, (int)response.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignedRequest_EntersOnlyDeclaredLegacyScope_AndPreservesRefreshChallenge(bool cookie)
    {
        await using var host = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<AuthenticationOptions>(options =>
            {
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            });
            services.Configure<MvcOptions>(options => options.Filters.Add(new ScopeProbe()));
        }));
        using var client = host.CreateClient();
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MyProjectDbContext>();
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = "member", SecurityStamp = "original" };
        var role = new ApplicationRole { Id = Guid.NewGuid(), Name = "Operator", Scope = RoleScope.Platform, GrantsAllPermissions = true };
        db.AddRange(user, role, new IdentityUserRole<Guid> { UserId = user.Id, RoleId = role.Id });
        var now = TimeProvider.System.GetUtcNow();
        var sessionId = Guid.NewGuid();
        db.Add(new UserSession
        {
            Id = sessionId,
            UserId = user.Id,
            CreatedAt = now.UtcDateTime,
            ExpiresAt = now.AddDays(1).UtcDateTime,
            IsPersistent = false
        });
        await db.SaveChangesAsync();
        var window = Assert.IsType<AccessTokenWindow>(AccessTokenWindow.TryCreate(now, TimeSpan.FromMinutes(10), now.AddDays(1).UtcDateTime));
        var token = await scope.ServiceProvider.GetRequiredService<ITokenProvider>().GenerateAccessToken(user, sessionId, window);
        if (cookie)
        {
            client.DefaultRequestHeaders.Add("Cookie", $"{CookieNames.AccessToken}={token}");
        }
        else
        {
            client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        }

        await Check(HttpMethod.Get, "/api/users/me", TenantScopeKind.SingleTenant);
        await Check(HttpMethod.Get, "/api/users/me/sessions", TenantScopeKind.Unresolved);
        await Check(HttpMethod.Get, "/api/v1/admin/assistant", TenantScopeKind.Unresolved);
        await Check(HttpMethod.Post, "/api/v1/admin/assistant/test", TenantScopeKind.SingleTenant);
        await Check(HttpMethod.Put, "/api/v1/assistant/personal-keys", TenantScopeKind.SingleTenant);
        await Check(HttpMethod.Get, "/api/v1/assistant/personal-keys", TenantScopeKind.Unresolved);
        await Check(HttpMethod.Delete, $"/api/v1/assistant/personal-keys/{Guid.NewGuid()}", TenantScopeKind.Unresolved);
        await Check(HttpMethod.Get, "/api/auth/external/providers", TenantScopeKind.Unresolved);

        user.SecurityStamp = "rotated";
        await db.SaveChangesAsync();
        foreach (var path in new[] { "/api/users/me", "/api/users/me/sessions", "/api/v1/admin/assistant" })
        {
            using var rejected = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
            await ProblemDetailsAssert.HasCodeAsync(rejected, 401, "auth_not_authenticated");
        }

        async Task Check(HttpMethod method, string path, TenantScopeKind expected)
        {
            using var request = new HttpRequestMessage(method, path);
            using var response = await client.SendAsync(request);
            Assert.Equal(expected.ToString(), await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync());
        }
    }

    // Observe the actual scope after authorization, before binding input or calling a service.
    private sealed class ScopeProbe : IResourceFilter
    {
        public void OnResourceExecuting(ResourceExecutingContext context)
        {
            var scope = context.HttpContext.RequestServices.GetRequiredService<ITenantContext>().Current;
            context.Result = new ContentResult { Content = scope.Kind.ToString() };
        }

        public void OnResourceExecuted(ResourceExecutedContext context) { }
    }
}
