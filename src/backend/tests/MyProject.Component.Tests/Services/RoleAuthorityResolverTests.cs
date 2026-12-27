using System.Collections.Frozen;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Identity.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Services;

public class RoleAuthorityResolverTests : IDisposable
{
    private readonly MyProjectDbContext _dbContext;
    private readonly RoleAuthorityResolver _sut;
    private readonly Guid _userId = Guid.NewGuid();

    public RoleAuthorityResolverTests()
    {
        _dbContext = TestDbContextFactory.Create();
        _sut = new RoleAuthorityResolver(_dbContext);
    }

    public void Dispose() => _dbContext.Dispose();

    [Fact]
    public async Task OperatorRole_YieldsEveryPlatformPermissionByName_NeverTheWildcard()
    {
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);

        var authority = await _sut.ResolvePlatformAsync(_userId);

        Assert.Equal(AppPermissions.Platform.Order(StringComparer.Ordinal),
            authority.Permissions.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(AppPermissions.Wildcard, authority.Permissions);
        Assert.Equal(300, authority.HierarchyRank);
        Assert.Equal([AppRoles.Superuser], authority.RoleNames);
    }

    [Fact]
    public async Task OperatorCustomRole_FollowsScopeAndFlag_NotTheSuperuserName()
    {
        var role = TestRoles.SeedPlatformAssigned(_dbContext, _userId, "Root");
        role.GrantsAllPermissions = true;
        await _dbContext.SaveChangesAsync();

        var authority = await _sut.ResolvePlatformAsync(_userId);

        Assert.Equal(AppPermissions.Platform.Order(StringComparer.Ordinal),
            authority.Permissions.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task MultiplePlatformRoles_YieldUnionOfClaimsAndHighestRank()
    {
        var viewer = TestRoles.SeedPlatformAssigned(_dbContext, _userId, "Viewer",
            AppPermissions.PlatformUsers.View, AppPermissions.Jobs.View);
        var jobs = TestRoles.SeedPlatformAssigned(_dbContext, _userId, "Jobs",
            AppPermissions.Jobs.View, AppPermissions.Jobs.Manage);
        jobs.Rank = 150;
        await _dbContext.SaveChangesAsync();

        var authority = await _sut.ResolvePlatformAsync(_userId);

        Assert.Equal(
            new[] { AppPermissions.Jobs.Manage, AppPermissions.Jobs.View, AppPermissions.PlatformUsers.View }
                .Order(StringComparer.Ordinal),
            authority.Permissions.Order(StringComparer.Ordinal));
        Assert.Equal(150, authority.HierarchyRank);
        Assert.Equal(new[] { viewer.Id, jobs.Id }.Order(), authority.RoleIds.Order());
    }

    [Fact]
    public async Task TenantRoles_ContributeNothing_AlongsideAPlatformRole()
    {
        // Tenant-scope roles, however ranked, flagged or granted, never reach platform authority.
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Admin, AppPermissions.Users.Manage, AppPermissions.Jobs.Manage);
        var root = TestRoles.SeedAssigned(_dbContext, _userId, "TenantRoot", AppPermissions.Users.View);
        root.GrantsAllPermissions = true;
        root.Rank = 999;
        var viewer = TestRoles.SeedPlatformAssigned(_dbContext, _userId, "Viewer", AppPermissions.PlatformUsers.View);
        await _dbContext.SaveChangesAsync();

        var authority = await _sut.ResolvePlatformAsync(_userId);

        Assert.Equal([viewer.Id], authority.RoleIds);
        Assert.Equal(["Viewer"], authority.RoleNames);
        Assert.Equal([AppPermissions.PlatformUsers.View], authority.Permissions);
        Assert.Equal(0, authority.HierarchyRank);
    }

    [Fact]
    public async Task OnlyTenantRoles_YieldEmptyAuthority()
    {
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Admin, AppPermissions.Users.Manage);
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.User);

        Assert.Same(UserAuthority.Empty, await _sut.ResolvePlatformAsync(_userId));
    }

    [Fact]
    public async Task TenantPermissionsOnPlatformRole_AreFiltered()
    {
        TestRoles.SeedPlatformAssigned(_dbContext, _userId, "Support",
            AppPermissions.Jobs.View, AppPermissions.Users.View, AppPermissions.Roles.Manage);

        var authority = await _sut.ResolvePlatformAsync(_userId);

        Assert.Equal([AppPermissions.Jobs.View], authority.Permissions);
    }

    [Fact]
    public async Task UnknownStoredPermissionsAndClaimTypes_AreIgnored()
    {
        // Values no longer (or never) defined, the wildcard and case variants are inert and never throw.
        var role = TestRoles.SeedPlatformAssigned(_dbContext, _userId, "Ops",
            AppPermissions.Jobs.View, "legacy.permission", AppPermissions.Wildcard, "JOBS.MANAGE");
        _dbContext.RoleClaims.Add(new IdentityRoleClaim<Guid>
        {
            RoleId = role.Id,
            ClaimType = "other",
            ClaimValue = AppPermissions.Jobs.Manage
        });
        await _dbContext.SaveChangesAsync();

        var authority = await _sut.ResolvePlatformAsync(_userId);

        Assert.Equal([AppPermissions.Jobs.View], authority.Permissions);
    }

    [Fact]
    public async Task UnknownRoleScope_FailsClosed()
    {
        var role = TestRoles.SeedPlatformAssigned(_dbContext, _userId, "Future", AppPermissions.Jobs.View);
        role.Scope = (RoleScope)99;
        role.GrantsAllPermissions = true;
        await _dbContext.SaveChangesAsync();

        Assert.Same(UserAuthority.Empty, await _sut.ResolvePlatformAsync(_userId));
    }

    [Fact]
    public async Task AssignmentToUnknownRoleId_ContributesNothing()
    {
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _userId, RoleId = Guid.NewGuid() });
        await _dbContext.SaveChangesAsync();

        Assert.Same(UserAuthority.Empty, await _sut.ResolvePlatformAsync(_userId));
    }

    [Fact]
    public async Task NoRoles_YieldEmptyAuthority_EvenWhenOthersHoldTheOperatorRole()
    {
        TestRoles.SeedAssigned(_dbContext, Guid.NewGuid(), AppRoles.Superuser);

        var authority = await _sut.ResolvePlatformAsync(_userId);

        Assert.Same(UserAuthority.Empty, authority);
        Assert.Empty(authority.RoleNames);
        Assert.Equal(0, authority.HierarchyRank);
        Assert.Empty(authority.Permissions);
    }

    [Fact]
    public async Task RevokedMembership_IsNotResolvedOnTheNextCall()
    {
        var role = TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);
        Assert.NotEmpty((await _sut.ResolvePlatformAsync(_userId)).Permissions);

        _dbContext.UserRoles.Remove(await _dbContext.UserRoles.SingleAsync(ur => ur.RoleId == role.Id));
        await _dbContext.SaveChangesAsync();

        Assert.Same(UserAuthority.Empty, await _sut.ResolvePlatformAsync(_userId));
    }

    [Fact]
    public async Task ReturnedPermissionSets_AreImmutable()
    {
        TestRoles.SeedPlatformAssigned(_dbContext, _userId, "Viewer", AppPermissions.PlatformUsers.View);
        var otherUser = Guid.NewGuid();
        TestRoles.SeedAssigned(_dbContext, otherUser, AppRoles.Superuser);

        var union = await _sut.ResolvePlatformAsync(_userId);
        var operatorAuthority = await _sut.ResolvePlatformAsync(otherUser);

        Assert.IsType<FrozenSet<string>>(union.Permissions, exactMatch: false);
        Assert.IsType<FrozenSet<string>>(operatorAuthority.Permissions, exactMatch: false);
        Assert.IsType<FrozenSet<string>>(UserAuthority.Empty.Permissions, exactMatch: false);
    }

    [Fact]
    public async Task RoleNameCollision_OnlyAssignedRoleIdContributes()
    {
        // Same name and case-variant name roles carry rank, the operator flags and claims the user
        // was never assigned. A join by name would leak all of them; the join by id leaks none.
        var assigned = TestRoles.SeedPlatformAssigned(_dbContext, _userId, "Ops", AppPermissions.Jobs.View);

        var caseVariant = TestRoles.Seed(_dbContext, "OPS");
        caseVariant.Scope = RoleScope.Platform;
        caseVariant.GrantsAllPermissions = true;
        caseVariant.Rank = 300;
        var sameName = TestRoles.Seed(_dbContext, "Ops");
        sameName.Scope = RoleScope.Platform;
        _dbContext.RoleClaims.Add(new IdentityRoleClaim<Guid>
        {
            RoleId = sameName.Id,
            ClaimType = AppPermissions.ClaimType,
            ClaimValue = AppPermissions.Jobs.Manage
        });
        await _dbContext.SaveChangesAsync();

        var authority = await _sut.ResolvePlatformAsync(_userId);

        // The unassigned "Ops" shares the name, so only the id proves which role contributed
        Assert.Equal([assigned.Id], authority.RoleIds);
        Assert.Equal(["Ops"], authority.RoleNames);
        Assert.Equal([AppPermissions.Jobs.View], authority.Permissions);
        Assert.Equal(0, authority.HierarchyRank);
    }
}
