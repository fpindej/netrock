using MyProject.Application.Identity.Constants;

namespace MyProject.Unit.Tests.Application;

public class AppRolesTests
{
    [Fact]
    public void All_ShouldContainUser()
    {
        Assert.Contains(AppRoles.User, AppRoles.All);
    }

    [Fact]
    public void All_ShouldContainAdmin()
    {
        Assert.Contains(AppRoles.Admin, AppRoles.All);
    }

    [Fact]
    public void All_ShouldContainSuperuser()
    {
        Assert.Contains(AppRoles.Superuser, AppRoles.All);
    }

    [Fact]
    public void All_ShouldHaveAtLeastThreeRoles()
    {
        Assert.True(AppRoles.All.Count >= 3);
    }

    [Fact]
    public void RoleConstants_ShouldHaveExpectedValues()
    {
        Assert.Equal("User", AppRoles.User);
        Assert.Equal("Admin", AppRoles.Admin);
        Assert.Equal("Superuser", AppRoles.Superuser);
    }

    [Fact]
    public void Definitions_ShouldCoverAllRoleConstants()
    {
        var definedNames = AppRoles.Definitions
            .OrderByDescending(d => d.Rank)
            .Select(d => d.Name)
            .ToList();

        Assert.Equal([AppRoles.Superuser, AppRoles.Admin, AppRoles.User], definedNames);
        Assert.Equal(definedNames.OrderBy(n => n), AppRoles.All.OrderBy(n => n));
    }

    [Fact]
    public void Definitions_RanksAreGappedAboveTheCustomRoleDefault()
    {
        // Custom roles start at 0 and may be ranked between the built-in roles, so every
        // built-in rank leaves room below it (the API exposes these values, so changing one is a
        // value change for API consumers)
        Assert.Equal([100, 200, 300], AppRoles.Definitions.Select(d => d.Rank).Order());
    }

    [Fact]
    public void Definitions_Superuser_ShouldGrantAllPermissionsWithNoDefaults()
    {
        var superuser = AppRoles.Definitions.Single(d => d.Name == AppRoles.Superuser);

        Assert.Equal(300, superuser.Rank);
        Assert.Equal(RoleScope.Platform, superuser.Scope);
        Assert.True(superuser.IsSystem);
        Assert.True(superuser.GrantsAllPermissions);
        Assert.Empty(superuser.DefaultPermissions);
    }

    [Fact]
    public void Definitions_Admin_ShouldHaveDefaultPermissionsWithoutRolesManage()
    {
        var admin = AppRoles.Definitions.Single(d => d.Name == AppRoles.Admin);

        Assert.Equal(200, admin.Rank);
        Assert.Equal(RoleScope.Tenant, admin.Scope);
        Assert.True(admin.IsSystem);
        Assert.False(admin.GrantsAllPermissions);
        Assert.Contains(AppPermissions.Users.View, admin.DefaultPermissions);
        Assert.Contains(AppPermissions.Users.Manage, admin.DefaultPermissions);
        Assert.Contains(AppPermissions.Users.AssignRoles, admin.DefaultPermissions);
        Assert.Contains(AppPermissions.Roles.View, admin.DefaultPermissions);
        Assert.DoesNotContain(AppPermissions.Roles.Manage, admin.DefaultPermissions);
    }

    [Fact]
    public void Definitions_User_ShouldBeSystemRoleWithoutPermissions()
    {
        var user = AppRoles.Definitions.Single(d => d.Name == AppRoles.User);

        Assert.Equal(100, user.Rank);
        Assert.Equal(RoleScope.Tenant, user.Scope);
        Assert.True(user.IsSystem);
        Assert.False(user.GrantsAllPermissions);
        Assert.Empty(user.DefaultPermissions);
    }

    [Fact]
    public void Definitions_Superuser_ShouldBeTheOnlyPlatformRole()
    {
        // The seeder validates the scope rules at startup; this pins the shipped shape
        var platformRoles = AppRoles.Definitions.Where(d => d.Scope == RoleScope.Platform).Select(d => d.Name);

        Assert.Equal([AppRoles.Superuser], platformRoles);
    }

    [Fact]
    public void Definitions_DefaultPermissions_ShouldAllBeKnownPermissions()
    {
        foreach (var definition in AppRoles.Definitions)
        {
            Assert.All(definition.DefaultPermissions, p => Assert.Contains(p, AppPermissions.All));
        }
    }

    [Fact]
    public void Definitions_DefaultPermissions_NeverGrantTheAssistant()
    {
        // The assistant sends questions to an external provider: an operator grants assistant.use
        // explicitly, never through a built-in role's defaults.
        Assert.All(AppRoles.Definitions, d => Assert.DoesNotContain(AppPermissions.Assistant.Use, d.DefaultPermissions));
    }
}
