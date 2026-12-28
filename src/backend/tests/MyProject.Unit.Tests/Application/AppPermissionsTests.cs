using System.Reflection;
using MyProject.Application.Identity.Constants;

namespace MyProject.Unit.Tests.Application;

public class AppPermissionsTests
{
    [Fact]
    public void All_ShouldBeNonEmpty()
    {
        Assert.NotEmpty(AppPermissions.All);
    }

    [Fact]
    public void All_ShouldHaveNoDuplicates()
    {
        Assert.Equal(AppPermissions.All.Count, AppPermissions.All.Distinct().Count());
    }

    [Fact]
    public void ByCategory_ShouldContainUsersCategory()
    {
        Assert.True(AppPermissions.ByCategory.ContainsKey("Users"));
    }

    [Fact]
    public void ByCategory_ShouldContainRolesCategory()
    {
        Assert.True(AppPermissions.ByCategory.ContainsKey("Roles"));
    }

    [Fact]
    public void ByCategory_ShouldContainJobsCategory()
    {
        Assert.True(AppPermissions.ByCategory.ContainsKey("Jobs"));
    }

    [Fact]
    public void ClaimType_ShouldBePermission()
    {
        Assert.Equal("permission", AppPermissions.ClaimType);
    }

    [Fact]
    public void UsersPermissions_ShouldExist()
    {
        Assert.Equal("users.view", AppPermissions.Users.View);
        Assert.Equal("users.manage", AppPermissions.Users.Manage);
        Assert.Equal("users.assign_roles", AppPermissions.Users.AssignRoles);
    }

    [Fact]
    public void RolesPermissions_ShouldExist()
    {
        Assert.Equal("roles.view", AppPermissions.Roles.View);
        Assert.Equal("roles.manage", AppPermissions.Roles.Manage);
    }

    [Fact]
    public void JobsPermissions_ShouldExist()
    {
        Assert.Equal("jobs.view", AppPermissions.Jobs.View);
        Assert.Equal("jobs.manage", AppPermissions.Jobs.Manage);
    }

    [Fact]
    public void ByCategory_ShouldContainOAuthProvidersCategory()
    {
        Assert.True(AppPermissions.ByCategory.ContainsKey("OAuthProviders"));
    }

    [Fact]
    public void OAuthProvidersPermissions_ShouldExist()
    {
        Assert.Equal("oauth_providers.view", AppPermissions.OAuthProviders.View);
        Assert.Equal("oauth_providers.manage", AppPermissions.OAuthProviders.Manage);
    }

    [Fact]
    public void All_ShouldContainEveryDefinedPermission()
    {
        Assert.Contains(AppPermissions.Users.View, AppPermissions.All);
        Assert.Contains(AppPermissions.Users.Manage, AppPermissions.All);
        Assert.Contains(AppPermissions.Users.AssignRoles, AppPermissions.All);
        Assert.Contains(AppPermissions.Roles.View, AppPermissions.All);
        Assert.Contains(AppPermissions.Roles.Manage, AppPermissions.All);
        Assert.Contains(AppPermissions.Jobs.View, AppPermissions.All);
        Assert.Contains(AppPermissions.Jobs.Manage, AppPermissions.All);
        Assert.Contains(AppPermissions.OAuthProviders.View, AppPermissions.All);
        Assert.Contains(AppPermissions.OAuthProviders.Manage, AppPermissions.All);
    }

    [Fact]
    public void ByCategory_TotalPermissions_ShouldMatchAll()
    {
        var totalFromCategories = AppPermissions.ByCategory.Values.Sum(list => list.Count);

        Assert.Equal(AppPermissions.All.Count, totalFromCategories);
    }

    [Fact]
    public void EveryPermissionClass_ShouldDeclareItsScope()
    {
        // There is no default scope: a new permission class without the attribute fails here
        // (and makes discovery throw at startup)
        var nestedClasses = typeof(AppPermissions).GetNestedTypes(BindingFlags.Public | BindingFlags.Static);

        Assert.NotEmpty(nestedClasses);
        Assert.All(nestedClasses, type =>
            Assert.True(type.GetCustomAttribute<PermissionScopeAttribute>() is not null,
                $"AppPermissions.{type.Name} lacks [PermissionScope]."));
    }

    [Theory]
    [InlineData("PlatformUsers", RoleScope.Platform)]
    [InlineData("PlatformRoles", RoleScope.Platform)]
    [InlineData("Users", RoleScope.Tenant)]
    [InlineData("WorkspaceMembers", RoleScope.Tenant)]
    [InlineData("Roles", RoleScope.Tenant)]
    [InlineData("OAuthProviders", RoleScope.Platform)]
    [InlineData("Jobs", RoleScope.Platform)]
    [InlineData("Audit", RoleScope.Platform)]
    [InlineData("Assistant", RoleScope.Tenant)]
    [InlineData("AssistantSettings", RoleScope.Platform)]
    [InlineData("Workspaces", RoleScope.Platform)]
    [InlineData("PlatformOperators", RoleScope.Platform)]
    public void PermissionClass_ShouldDeclareExpectedScope(string category, RoleScope expected)
    {
        var type = typeof(AppPermissions).GetNestedType(category, BindingFlags.Public);

        Assert.NotNull(type);
        Assert.Equal(expected, type.GetCustomAttribute<PermissionScopeAttribute>()?.Scope);
        Assert.All(AppPermissions.ByCategory[category], p => Assert.Equal(expected, p.Scope));
    }

    [Fact]
    public void Platform_ShouldContainExactlyThePlatformScopePermissions()
    {
        Assert.Equal(
            new[]
            {
                AppPermissions.AssistantSettings.Manage,
                AppPermissions.Audit.View,
                AppPermissions.Jobs.Manage, AppPermissions.Jobs.View,
                AppPermissions.OAuthProviders.Manage, AppPermissions.OAuthProviders.View,
                AppPermissions.PlatformRoles.Manage, AppPermissions.PlatformRoles.View,
                AppPermissions.PlatformUsers.AssignRoles, AppPermissions.PlatformUsers.Manage,
                AppPermissions.PlatformUsers.ManageTwoFactor, AppPermissions.PlatformUsers.View,
                AppPermissions.PlatformUsers.ViewPii, AppPermissions.PlatformOperators.Recover,
                AppPermissions.Workspaces.Manage
            },
            AppPermissions.Platform.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void GetScope_ShouldReturnTheDeclaredScope()
    {
        Assert.Equal(RoleScope.Tenant, AppPermissions.GetScope(AppPermissions.Users.View));
        Assert.Equal(RoleScope.Tenant, AppPermissions.GetScope(AppPermissions.Roles.Manage));
        Assert.Equal(RoleScope.Platform, AppPermissions.GetScope(AppPermissions.Jobs.View));
        Assert.Equal(RoleScope.Platform, AppPermissions.GetScope(AppPermissions.OAuthProviders.Manage));
        Assert.Equal(RoleScope.Platform, AppPermissions.GetScope(AppPermissions.Audit.View));
    }

    [Theory]
    [InlineData("legacy.permission")]
    [InlineData(AppPermissions.Wildcard)]
    [InlineData("USERS.VIEW")]
    [InlineData("")]
    public void GetScope_UnknownPermission_ShouldThrow(string permission)
    {
        var exception = Assert.Throws<ArgumentException>(() => AppPermissions.GetScope(permission));

        Assert.Equal("permission", exception.ParamName);
    }
}
