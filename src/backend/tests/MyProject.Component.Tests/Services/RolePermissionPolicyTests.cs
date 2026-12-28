using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Identity.Services;

namespace MyProject.Component.Tests.Services;

public class RolePermissionPolicyTests
{
    [Fact]
    public void EffectiveForWorkspace_OnlyReviewedPermissionsAreEligible()
    {
        var grants = RolePermissionPolicy.EffectiveForWorkspace(
            [.. AppPermissions.All, AppPermissions.Wildcard, "ROLES.VIEW", "legacy.permission", null]);

        Assert.True(grants.SetEquals(
        [
            AppPermissions.WorkspaceMembers.Manage, AppPermissions.Roles.View, AppPermissions.Assistant.Use, AppPermissions.Assistant.History,
            AppPermissions.Assistant.PersonalKeys, AppPermissions.Assistant.WorkspaceKeys,
            AppPermissions.Assistant.Premium, AppPermissions.Assistant.Restricted
        ]));
    }

    [Fact]
    public void Effective_TenantRole_DropsPlatformPermissions()
    {
        var effective = RolePermissionPolicy.Effective(RoleScope.Tenant,
        [
            AppPermissions.Users.View, AppPermissions.Jobs.View, AppPermissions.Roles.Manage,
            AppPermissions.OAuthProviders.Manage
        ]);

        Assert.Equal([AppPermissions.Users.View, AppPermissions.Roles.Manage], effective);
    }

    [Fact]
    public void Effective_PlatformRole_DropsTenantPermissions()
    {
        var effective = RolePermissionPolicy.Effective(RoleScope.Platform,
            [AppPermissions.Jobs.Manage, AppPermissions.Users.View]);

        Assert.Equal([AppPermissions.Jobs.Manage], effective);
    }

    [Theory]
    [InlineData(RoleScope.Tenant)]
    [InlineData(RoleScope.Platform)]
    public void Effective_UnknownStoredValues_AreInertAndNeverThrow(RoleScope scope)
    {
        // A removed permission, the wildcard (never grantable through a stored claim), a case
        // variant and an empty or missing value are all dropped
        var effective = RolePermissionPolicy.Effective(scope,
            [AppPermissions.Users.View, "legacy.permission", AppPermissions.Wildcard, "USERS.VIEW", "", null]);

        Assert.Equal(scope == RoleScope.Platform ? [] : new[] { AppPermissions.Users.View }, effective);
    }

    [Fact]
    public void Effective_UndefinedScope_FailsClosed()
    {
        var effective = RolePermissionPolicy.Effective((RoleScope)99,
            [AppPermissions.Users.View, AppPermissions.Jobs.View]);

        Assert.Empty(effective);
    }

    [Fact]
    public void Effective_NoStoredValues_ReturnsEmpty()
    {
        Assert.Empty(RolePermissionPolicy.Effective(RoleScope.Platform, []));
    }

    [Fact]
    public void EffectiveForAuthority_PlatformOperatorRole_IsExactlyTheWildcardIgnoringStoredClaims()
    {
        var effective = RolePermissionPolicy.EffectiveForAuthority(RoleScope.Platform, true,
            [AppPermissions.Users.View]);

        Assert.Equal([AppPermissions.Wildcard], effective);
    }

    [Theory]
    [InlineData(RoleScope.Tenant, true)]
    [InlineData(RoleScope.Tenant, false)]
    [InlineData(RoleScope.Platform, false)]
    public void EffectiveForAuthority_AnyOtherRole_IsTheEffectiveSet(RoleScope scope, bool grantsAll)
    {
        string?[] stored = [AppPermissions.Users.View, AppPermissions.Jobs.View, AppPermissions.Wildcard];

        Assert.Equal(RolePermissionPolicy.Effective(scope, stored),
            RolePermissionPolicy.EffectiveForAuthority(scope, grantsAll, stored));
    }
}
