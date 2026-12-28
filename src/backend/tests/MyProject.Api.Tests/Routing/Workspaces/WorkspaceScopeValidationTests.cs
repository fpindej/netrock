using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Tenancy;
using MyProject.WebApi.Authorization;
using MyProject.WebApi.Routing;

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>Startup validation in both directions: what a workspace action needs, and what only it may use.</summary>
public sealed class WorkspaceScopeValidationTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string Route = "api/v1/t/{tenantId:workspaceId}/items";

    private static readonly RequestScopeAttribute Workspace = new(RequestScopeKind.Workspace);
    private static readonly AuthorizeAttribute Auth = new();
    private static readonly RequireWorkspacePermissionAttribute Roles = new(AppPermissions.Roles.View);

    private readonly CustomWebApplicationFactory _factory;

    public WorkspaceScopeValidationTests(CustomWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public void WorkspaceAction_AllowsMembershipOnlyOrExactWorkspaceGrants()
    {
        Accept(Route, Workspace, Auth);
        Accept(Route, Workspace, Auth, Roles, new RequireWorkspacePermissionAttribute(AppPermissions.Assistant.Use));
        Accept("api/v1/t/{tenantId:workspaceId}", Workspace, Auth, Roles);
        Reject(Route, Workspace, Auth, new RequireWorkspacePermissionAttribute(AppPermissions.WorkspaceMembers.Manage));
    }

    [Fact]
    public void WorkspaceAction_RejectsCompetingMvcBindings()
    {
        static ControllerActionDescriptor Action(string name, BindingSource source, Type type, string? alias = null) =>
            new()
            {
                Parameters =
                [
                    new ParameterDescriptor
                    {
                        Name = name,
                        ParameterType = type,
                        BindingInfo = new BindingInfo { BindingSource = source, BinderModelName = alias }
                    }
                ]
            };

        Accept(Route, Workspace, Auth, Action("tenantId", BindingSource.Path, typeof(Guid)));
        Accept(Route, Workspace, Auth, Action("name", BindingSource.Query, typeof(string)));
        Reject(Route, Workspace, Auth, Action("tenantId", BindingSource.Header, typeof(Guid), "X-Org"));
        Reject(Route, Workspace, Auth, Action("org", BindingSource.Query, typeof(Guid), "workspaceId"));
        Reject(Route, Workspace, Auth, Action("TenantId", BindingSource.Form, typeof(Guid)));
        Reject(Route, Workspace, Auth, Action("input", BindingSource.Body, typeof(BodySelector)));
        Reject(Route, Workspace, Auth, Action("input", BindingSource.Form, typeof(FormSelector)));
    }

    private sealed record BodySelector([property: JsonPropertyName("tenantId")] Guid Organization);

    private sealed record FormSelector([property: FromForm(Name = "WorkspaceId")] Guid Organization);

    [Fact]
    public void WorkspaceAction_RejectsGlobalAuthorityAndUnknownPolicies()
    {
        Reject(Route, Workspace);
        Reject(Route, Workspace, Auth, new AllowAnonymousAttribute());
        Reject(Route, Workspace, new AuthorizeAttribute { Roles = "Admin" });
        Reject(Route, Workspace, new AuthorizeAttribute { AuthenticationSchemes = "other" });
        Reject(Route, Workspace, new RequirePermissionAttribute(AppPermissions.Roles.View));
        Reject(Route, Workspace, new AuthorizeAttribute("SomePolicy"));
        Reject(Route, Workspace, new RequireWorkspacePermissionAttribute(AppPermissions.Users.View));
        Reject(Route, Workspace, new RequireWorkspacePermissionAttribute("Roles.View"));
        Reject(Route, Workspace, new RequireWorkspacePermissionAttribute(AppPermissions.Wildcard));
        Reject(Route, Workspace, Auth, new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        Reject(Route, Workspace, Auth, new RequirementData(new WorkspacePermissionRequirement(AppPermissions.Roles.View)));
        var plain = new Endpoint(null, new EndpointMetadataCollection(Workspace, Auth), "Example.Action");
        Assert.Throws<InvalidOperationException>(() => RequestScopeValidation.Validate(plain));
    }

    [Theory]
    [InlineData("api/v1/x/{tenantId:workspaceId}/items")]
    [InlineData("api/v2/t/{tenantId:workspaceId}/items")]
    [InlineData("API/v1/t/{tenantId:workspaceId}/items")]
    [InlineData("v1/api/t/{tenantId:workspaceId}/items")]
    [InlineData("api/v1/t/{tenantId}/items")]
    [InlineData("api/v1/t/{tenantId:guid}/items")]
    [InlineData("api/v1/t/{tenantId:workspaceId:guid}/items")]
    [InlineData("api/v1/t/{tenantId:workspaceId?}")]
    [InlineData("api/v1/t/{tenantId:workspaceId=x}")]
    [InlineData("api/v1/t/{workspaceId:workspaceId}/items")]
    [InlineData("api/v1/t/{tenantId:workspaceId}/{workspaceId}")]
    [InlineData("api/v1/t/{tenantId:workspaceId}.{format}")]
    [InlineData("api/v1/t")]
    public void WorkspaceAction_RequiresTheCanonicalRoute(string route) => Reject(route, Workspace, Auth, Roles);

    [Theory]
    [InlineData(RequestScopeKind.Account, "api/v1/t/{id}/items")]
    [InlineData(RequestScopeKind.Account, "API/V1/T")]
    [InlineData(RequestScopeKind.Account, "api/v1/items/{tenantId}")]
    [InlineData(RequestScopeKind.Account, "api/v1/items/{TenantId:guid}")]
    [InlineData(RequestScopeKind.Account, "api/v1/items/{workspaceId}")]
    [InlineData(RequestScopeKind.Account, "api/v1/t/{tenantId:workspaceId}/items")]
    public void OtherScopes_CannotUseTheWorkspaceRoute(RequestScopeKind kind, string route) =>
        Reject(route, new RequestScopeAttribute(kind), Auth);

    [Fact]
    public void OtherScopes_CannotUseWorkspaceRequirements()
    {
        var account = new RequestScopeAttribute(RequestScopeKind.Account);
        var platform = new RequestScopeAttribute(RequestScopeKind.Platform);
        var jobs = new RequirePermissionAttribute(AppPermissions.Jobs.View);
        Accept("api/v1/items", account, Auth);

        Reject("api/v1/items", account, Roles);
        Reject("api/v1/items", account, new AuthorizeAttribute("workspacepermission:roles.view"));
        Reject("api/v1/items", account, Auth,
            new AuthorizationPolicyBuilder().AddRequirements(new WorkspacePermissionRequirement(AppPermissions.Roles.View)).Build());
        Reject("api/v1/items", platform, jobs,
            new RequirementData(new WorkspacePermissionRequirement(AppPermissions.Roles.View)));
        Reject("api/v1/items", new RequestScopeAttribute(RequestScopeKind.Public), Roles, new AllowAnonymousAttribute());
    }

    [Fact]
    public void ProductionHost_ExposesOnlyReviewedWorkspaceRoutes()
    {
        var routes = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .Where(endpoint => RequestScopeAttribute.Require(endpoint) == RequestScopeKind.Workspace)
            .Cast<RouteEndpoint>()
            .Select(endpoint => endpoint.Metadata.GetRequiredMetadata<IHttpMethodMetadata>().HttpMethods.Single()
                + " " + endpoint.RoutePattern.RawText).Order(StringComparer.Ordinal);
        const string prefix = "api/v1/t/{tenantId:workspaceId}/";
        Assert.Equal([
            "DELETE " + prefix + "assistant/history/{expectedMembershipId:guid}/{id:guid}",
            "GET " + prefix + "assistant/history/{expectedMembershipId:guid}",
            "GET " + prefix + "assistant/history/{expectedMembershipId:guid}/{id:guid}",
            "GET " + prefix + "assistant/personal-keys",
            "GET " + prefix + "assistant/policy",
            "GET " + prefix + "assistant/status",
            "GET " + prefix + "assistant/workspace-keys",
            "GET " + prefix + "audit",
            "GET " + prefix + "authority",
            "GET " + prefix + "invitations",
            "GET " + prefix + "members",
            "GET " + prefix + "ownership-transfers",
            "GET " + prefix + "roles",
            "GET " + prefix + "roles/{roleId:guid}/placements",
            "PATCH " + prefix + "assistant/history/{expectedMembershipId:guid}/{id:guid}",
            "POST " + prefix + "assistant/help",
            "POST " + prefix + "assistant/history/{expectedMembershipId:guid}",
            "POST " + prefix + "assistant/workspace-keys/test",
            "POST " + prefix + "invitations",
            "POST " + prefix + "invitations/{invitationId:guid}/revoke",
            "POST " + prefix + "members/{membershipId:guid}/remove",
            "POST " + prefix + "ownership-transfers",
            "POST " + prefix + "ownership-transfers/{offerId:guid}/withdraw",
            "POST " + prefix + "roles",
            "POST " + prefix + "roles/{roleId:guid}/delete",
            "PUT " + prefix + "assistant/personal-keys",
            "PUT " + prefix + "assistant/policy",
            "PUT " + prefix + "assistant/workspace-keys",
            "PUT " + prefix + "members/{membershipId:guid}/roles",
            "PUT " + prefix + "members/{membershipId:guid}/suspension",
            "PUT " + prefix + "name",
            "PUT " + prefix + "roles/{roleId:guid}/name",
            "PUT " + prefix + "roles/{roleId:guid}/permissions",
            "PUT " + prefix + "roles/{roleId:guid}/position"
        ], routes);
    }

    [Theory]
    [InlineData("0f8fad5b-d9cb-469f-a165-70867728950e", true)]
    [InlineData("0F8FAD5B-D9CB-469F-A165-70867728950E", false)]
    [InlineData("0f8fad5bd9cb469fa16570867728950e", false)]
    [InlineData("{0f8fad5b-d9cb-469f-a165-70867728950e}", false)]
    [InlineData(" 0f8fad5b-d9cb-469f-a165-70867728950e", false)]
    [InlineData("00000000-0000-0000-0000-000000000000", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void WorkspaceId_AcceptsOnlyTheCanonicalForm(string? value, bool expected)
    {
        Assert.Equal(expected, WorkspaceRoute.TryParse(value, out var id));
        Assert.Equal(expected, id != Guid.Empty);
        var values = new RouteValueDictionary { ["tenantId"] = value };
        Assert.Equal(expected, new WorkspaceIdRouteConstraint().Match(null, null, "tenantId", values, RouteDirection.IncomingRequest));
    }

    private static void Accept(string route, params object[] metadata) => RequestScopeValidation.Validate(Endpoint(route, metadata));

    private static void Reject(string route, params object[] metadata)
    {
        var error = Assert.Throws<InvalidOperationException>(() => RequestScopeValidation.Validate(Endpoint(route, metadata)));
        Assert.Contains("Example.Action", error.Message);
    }

    private static RouteEndpoint Endpoint(string route, object[] metadata) => new(_ => Task.CompletedTask,
        RoutePatternFactory.Parse(route), 0, new EndpointMetadataCollection(metadata), "Example.Action");

    private sealed class RequirementData(IAuthorizationRequirement requirement) : IAuthorizationRequirementData
    {
        public IEnumerable<IAuthorizationRequirement> GetRequirements() => [requirement];
    }
}
