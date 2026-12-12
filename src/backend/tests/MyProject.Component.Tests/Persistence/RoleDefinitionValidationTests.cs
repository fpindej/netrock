using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Persistence.Extensions;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// One test per startup validation rule of the role definitions, plus the shipped definitions.
/// </summary>
public class RoleDefinitionValidationTests
{
    private static RoleDefinition Definition(string name, int rank, RoleScope scope, bool isSystem = true,
        bool grantsAll = false, IReadOnlyList<string>? defaultPermissions = null)
        => new(name, null, rank, scope, isSystem, grantsAll, defaultPermissions ?? []);

    [Fact]
    public void ShippedDefinitions_PassValidation()
    {
        var exception = Record.Exception(() => ApplicationBuilderExtensions.ValidateRoleDefinitions(AppRoles.Definitions));

        Assert.Null(exception);
    }

    [Fact]
    public void NegativeRankDefinition_Throws()
    {
        RoleDefinition[] definitions =
        [
            Definition("Operator", 300, RoleScope.Platform, grantsAll: true),
            Definition("User", 100, RoleScope.Tenant),
            Definition("Guest", -100, RoleScope.Tenant)
        ];

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ApplicationBuilderExtensions.ValidateRoleDefinitions(definitions));

        Assert.Contains("Role ranks cannot be negative", exception.Message);
        Assert.Contains("Guest", exception.Message);
        Assert.DoesNotContain("User", exception.Message);
    }

    [Fact]
    public void GrantsAllOnTenantDefinition_Throws()
    {
        RoleDefinition[] definitions =
        [
            Definition("Operator", 300, RoleScope.Platform, grantsAll: true),
            Definition("Owner", 200, RoleScope.Tenant, grantsAll: true)
        ];

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ApplicationBuilderExtensions.ValidateRoleDefinitions(definitions));

        Assert.Contains("Only platform-scope roles may grant all permissions", exception.Message);
        Assert.Contains("Owner", exception.Message);
        Assert.DoesNotContain("Operator", exception.Message);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(100)]
    public void PlatformRankNotAboveEveryTenantRank_Throws(int platformRank)
    {
        RoleDefinition[] definitions =
        [
            Definition("Operator", platformRank, RoleScope.Platform, grantsAll: true),
            Definition("Admin", 200, RoleScope.Tenant),
            Definition("User", 100, RoleScope.Tenant)
        ];

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ApplicationBuilderExtensions.ValidateRoleDefinitions(definitions));

        Assert.Contains("must rank above every tenant-scope role", exception.Message);
        Assert.Contains("Operator", exception.Message);
    }

    [Fact]
    public void TenantDefinitionWithPlatformDefaultPermission_Throws()
    {
        RoleDefinition[] definitions =
        [
            Definition("Operator", 300, RoleScope.Platform, grantsAll: true),
            Definition("Admin", 200, RoleScope.Tenant,
                defaultPermissions: [AppPermissions.Users.View, AppPermissions.Jobs.View])
        ];

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ApplicationBuilderExtensions.ValidateRoleDefinitions(definitions));

        Assert.Contains("cannot have platform-scope default permissions", exception.Message);
        Assert.Contains("Admin", exception.Message);
    }

    [Fact]
    public void NonSystemPlatformDefinition_Throws()
    {
        RoleDefinition[] definitions =
        [
            Definition("Operator", 300, RoleScope.Platform, isSystem: false, grantsAll: true),
            Definition("Admin", 200, RoleScope.Tenant)
        ];

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ApplicationBuilderExtensions.ValidateRoleDefinitions(definitions));

        Assert.Contains("must be system roles", exception.Message);
        Assert.Contains("Operator", exception.Message);
    }

    [Fact]
    public void NonOperatorPlatformDefinitionRankedAboveOperator_Throws()
    {
        // Every other rule passes: the support role is a platform-scope system role above every
        // tenant role. But its holders would outrank every operator, and the hierarchy checks
        // alone decide who may lock, delete or demote a user.
        RoleDefinition[] definitions =
        [
            Definition("Operator", 300, RoleScope.Platform, grantsAll: true),
            Definition("PlatformSupport", 400, RoleScope.Platform, defaultPermissions: [AppPermissions.Users.Manage]),
            Definition("Admin", 200, RoleScope.Tenant)
        ];

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ApplicationBuilderExtensions.ValidateRoleDefinitions(definitions));

        Assert.Contains("Platform-operator roles must carry the highest rank of all roles (400)", exception.Message);
        Assert.Contains("Operator", exception.Message);
        Assert.DoesNotContain("PlatformSupport", exception.Message);
    }

    [Fact]
    public void PlatformDefinitionWithPlatformDefaultPermissions_Passes()
    {
        // Platform permissions are only restricted on tenant-scope definitions, and another
        // platform role may share the operator's top rank
        RoleDefinition[] definitions =
        [
            Definition("Operator", 300, RoleScope.Platform, grantsAll: true),
            Definition("PlatformSupport", 300, RoleScope.Platform, defaultPermissions: [AppPermissions.Jobs.View]),
            Definition("Admin", 200, RoleScope.Tenant, defaultPermissions: [AppPermissions.Users.View])
        ];

        var exception = Record.Exception(() => ApplicationBuilderExtensions.ValidateRoleDefinitions(definitions));

        Assert.Null(exception);
    }

    [Fact]
    public void SingleScopeDefinitions_SkipTheRankRule()
    {
        RoleDefinition[] tenantOnly = [Definition("Admin", 200, RoleScope.Tenant), Definition("User", 100, RoleScope.Tenant)];
        RoleDefinition[] platformOnly = [Definition("Operator", 0, RoleScope.Platform, grantsAll: true)];

        Assert.Null(Record.Exception(() => ApplicationBuilderExtensions.ValidateRoleDefinitions(tenantOnly)));
        Assert.Null(Record.Exception(() => ApplicationBuilderExtensions.ValidateRoleDefinitions(platformOnly)));
    }
}
