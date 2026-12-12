using MyProject.Application.Identity.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;

namespace MyProject.Component.Tests.Services;

public class RoleAuthorityRulesTests
{
    /// <summary>
    /// Every combination of scope and grants-all flag, plus an undefined scope value, which must
    /// fail closed.
    /// </summary>
    public static TheoryData<RoleScope, bool, bool> OperatorCases => new()
    {
        { RoleScope.Platform, true, true },
        { RoleScope.Platform, false, false },
        { RoleScope.Tenant, true, false },
        { RoleScope.Tenant, false, false },
        { (RoleScope)99, true, false }
    };

    [Theory]
    [MemberData(nameof(OperatorCases))]
    public void IsPlatformOperatorRole_MatchesTruthTable(RoleScope scope, bool grantsAll, bool expected)
    {
        Assert.Equal(expected, RoleAuthorityRules.IsPlatformOperatorRole(scope, grantsAll));
    }

    [Theory]
    [MemberData(nameof(OperatorCases))]
    public void IsPlatformOperatorRoleExpression_AgreesWithPredicate(RoleScope scope, bool grantsAll,
        bool expected)
    {
        var isOperator = RoleAuthorityRules.IsPlatformOperatorRoleExpression.Compile();

        Assert.Equal(expected,
            isOperator(new ApplicationRole { Scope = scope, GrantsAllPermissions = grantsAll }));
    }

    [Fact]
    public async Task IsPlatformOperatorRoleExpression_SelectsOnlyOperatorRolesInQueries()
    {
        await using var dbContext = TestDbContextFactory.Create();
        var platformOperator = AddRole("Operator", RoleScope.Platform, grantsAll: true);
        AddRole("PlatformSupport", RoleScope.Platform, grantsAll: false);
        AddRole("LegacyRoot", RoleScope.Tenant, grantsAll: true);
        AddRole("Member", RoleScope.Tenant, grantsAll: false);
        await dbContext.SaveChangesAsync();

        var operatorIds = dbContext.Roles
            .Where(RoleAuthorityRules.IsPlatformOperatorRoleExpression)
            .Select(r => r.Id)
            .ToList();

        Assert.Equal([platformOperator.Id], operatorIds);

        ApplicationRole AddRole(string name, RoleScope scope, bool grantsAll)
        {
            var role = TestRoles.Create(name);
            role.Scope = scope;
            role.GrantsAllPermissions = grantsAll;
            dbContext.Roles.Add(role);
            return role;
        }
    }
}
