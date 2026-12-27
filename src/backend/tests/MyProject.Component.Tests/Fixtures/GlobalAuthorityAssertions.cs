using Microsoft.EntityFrameworkCore;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>Assertions on the global (role-based) authority a newly created account holds.</summary>
internal static class GlobalAuthorityAssertions
{
    /// <summary>
    /// Asserts that the account holds no global role and that the real resolver grants it no rank or permission,
    /// when resolving platform access.
    /// </summary>
    public static async Task AssertNoGlobalAuthorityAsync(MyProjectDbContext verify, Guid userId)
    {
        Assert.False(await verify.UserRoles.AnyAsync(userRole => userRole.UserId == userId));

        var authority = await new RoleAuthorityResolver(verify).ResolvePlatformAsync(userId);
        Assert.Empty(authority.RoleIds);
        Assert.Empty(authority.RoleNames);
        Assert.Equal(0, authority.HierarchyRank);
        Assert.Empty(authority.Permissions);
    }
}
