using System.Collections.Frozen;
using Microsoft.AspNetCore.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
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

    public static TheoryData<TenantScope> ResolvingScopes => new() { TenantScope.SingleTenant, TenantScope.System };

    [Theory]
    [MemberData(nameof(ResolvingScopes))]
    public async Task PlatformOperatorRole_YieldsOnlyWildcard(TenantScope scope)
    {
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);
        TestRoles.SeedAssigned(_dbContext, _userId, "Ops", AppPermissions.Users.ViewPii);

        var authority = await _sut.ResolveAsync(_userId, scope);

        Assert.Equal([AppPermissions.Wildcard], authority.Permissions);
        Assert.Equal(300, authority.HierarchyRank);
        Assert.Equal(new[] { AppRoles.Superuser, "Ops" }.Order(StringComparer.Ordinal),
            authority.RoleNames.Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(ResolvingScopes))]
    public async Task MultipleRoles_YieldsUnionOfClaimsAndHighestRank(TenantScope scope)
    {
        var admin = TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Admin,
            AppPermissions.Users.View, AppPermissions.Users.Manage);
        var ops = TestRoles.SeedAssigned(_dbContext, _userId, "Ops",
            AppPermissions.Users.View, AppPermissions.Users.ViewPii);

        var authority = await _sut.ResolveAsync(_userId, scope);

        Assert.Equal(
            new[] { AppPermissions.Users.Manage, AppPermissions.Users.View, AppPermissions.Users.ViewPii },
            authority.Permissions.Order(StringComparer.Ordinal));
        Assert.Equal(200, authority.HierarchyRank);
        Assert.Equal(new[] { admin.Id, ops.Id }.Order(), authority.RoleIds.Order());
        Assert.Equal(new[] { AppRoles.Admin, "Ops" }.Order(StringComparer.Ordinal),
            authority.RoleNames.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task NonPermissionClaims_AreIgnored()
    {
        var role = TestRoles.SeedAssigned(_dbContext, _userId, "Ops", AppPermissions.Users.ViewPii);
        _dbContext.RoleClaims.Add(new IdentityRoleClaim<Guid>
        {
            RoleId = role.Id,
            ClaimType = "other",
            ClaimValue = AppPermissions.Users.Manage
        });
        await _dbContext.SaveChangesAsync();

        var authority = await _sut.ResolveAsync(_userId, TenantScope.SingleTenant);

        Assert.Equal([AppPermissions.Users.ViewPii], authority.Permissions);
    }

    [Fact]
    public async Task GrantsAllTenantRole_YieldsNoWildcard()
    {
        // The grants-all flag is inert on a tenant-scope role: the role contributes only its
        // permitted claims and never the wildcard
        var role = TestRoles.SeedAssigned(_dbContext, _userId, "Root", AppPermissions.Users.View);
        role.GrantsAllPermissions = true;
        await _dbContext.SaveChangesAsync();

        var authority = await _sut.ResolveAsync(_userId, TenantScope.SingleTenant);

        Assert.Equal([AppPermissions.Users.View], authority.Permissions);
        Assert.DoesNotContain(AppPermissions.Wildcard, authority.Permissions);
    }

    [Fact]
    public async Task PlatformOperatorCustomRole_YieldsOnlyWildcard()
    {
        // The wildcard follows the scope and the flag, not the Superuser name
        var role = TestRoles.SeedAssigned(_dbContext, _userId, "Root");
        role.Scope = RoleScope.Platform;
        role.GrantsAllPermissions = true;
        await _dbContext.SaveChangesAsync();

        var authority = await _sut.ResolveAsync(_userId, TenantScope.SingleTenant);

        Assert.Equal([AppPermissions.Wildcard], authority.Permissions);
    }

    [Fact]
    public async Task PlatformClaimsOnTenantRole_AreFiltered()
    {
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Admin,
            AppPermissions.Users.View, AppPermissions.Jobs.View, AppPermissions.OAuthProviders.Manage);

        var authority = await _sut.ResolveAsync(_userId, TenantScope.SingleTenant);

        Assert.Equal([AppPermissions.Users.View], authority.Permissions);
    }

    [Fact]
    public async Task PlatformClaimsOnPlatformRole_AreKept()
    {
        // A platform-scope role that does not grant everything contributes its platform claims
        var role = TestRoles.SeedAssigned(_dbContext, _userId, "PlatformSupport",
            AppPermissions.Jobs.View, AppPermissions.Users.View);
        role.Scope = RoleScope.Platform;
        await _dbContext.SaveChangesAsync();

        var authority = await _sut.ResolveAsync(_userId, TenantScope.SingleTenant);

        Assert.Equal(new[] { AppPermissions.Jobs.View, AppPermissions.Users.View },
            authority.Permissions.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task UnknownStoredPermissions_AreIgnored()
    {
        // Values no longer (or never) defined are inert and never throw
        TestRoles.SeedAssigned(_dbContext, _userId, "Ops",
            AppPermissions.Users.View, "legacy.permission", AppPermissions.Wildcard, "USERS.VIEW");

        var authority = await _sut.ResolveAsync(_userId, TenantScope.SingleTenant);

        Assert.Equal([AppPermissions.Users.View], authority.Permissions);
    }

    [Fact]
    public async Task NoRoles_YieldsRankZeroAndEmptySet()
    {
        TestRoles.SeedAssigned(_dbContext, Guid.NewGuid(), AppRoles.Superuser);

        var authority = await _sut.ResolveAsync(_userId, TenantScope.SingleTenant);

        Assert.Empty(authority.RoleNames);
        Assert.Equal(0, authority.HierarchyRank);
        Assert.Empty(authority.Permissions);
    }

    [Fact]
    public async Task CustomRoleOnly_YieldsRankZero()
    {
        TestRoles.SeedAssigned(_dbContext, _userId, "Ops", AppPermissions.Users.ViewPii);

        var authority = await _sut.ResolveAsync(_userId, TenantScope.SingleTenant);

        Assert.Equal(0, authority.HierarchyRank);
    }

    [Fact]
    public async Task RankedCustomRole_RaisesTheHierarchyRankAboveUser()
    {
        // Ranks come from the stored role rows: a custom role ranked between the built-in roles
        // gives its holder authority over plain users
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.User);
        var support = TestRoles.SeedAssigned(_dbContext, _userId, "Support", AppPermissions.Users.View);
        support.Rank = 150;
        _dbContext.SaveChanges();

        var authority = await _sut.ResolveAsync(_userId, TenantScope.SingleTenant);

        Assert.Equal(150, authority.HierarchyRank);
    }

    [Fact]
    public async Task UnresolvedScope_YieldsEmptyAuthority()
    {
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Admin, AppPermissions.Users.View);

        var authority = await _sut.ResolveAsync(_userId, default);

        Assert.Same(UserAuthority.Empty, authority);
        Assert.Empty(authority.RoleNames);
        Assert.Equal(0, authority.HierarchyRank);
        Assert.Empty(authority.Permissions);
    }

    [Fact]
    public async Task TenantScope_FailsClosedToEmptyAuthority()
    {
        // Tenant filtering does not exist yet; a tenant scope must never resolve the user's
        // platform-wide roles.
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);

        var authority = await _sut.ResolveAsync(_userId, TenantScope.ForTenant(Guid.NewGuid()));

        Assert.Same(UserAuthority.Empty, authority);
    }

    [Fact]
    public async Task ReturnedPermissionSets_AreImmutable()
    {
        TestRoles.SeedAssigned(_dbContext, _userId, "Ops", AppPermissions.Users.ViewPii);
        var otherUser = Guid.NewGuid();
        TestRoles.SeedAssigned(_dbContext, otherUser, AppRoles.Superuser);

        var union = await _sut.ResolveAsync(_userId, TenantScope.SingleTenant);
        var wildcard = await _sut.ResolveAsync(otherUser, TenantScope.SingleTenant);

        Assert.IsType<FrozenSet<string>>(union.Permissions, exactMatch: false);
        Assert.IsType<FrozenSet<string>>(wildcard.Permissions, exactMatch: false);
        Assert.IsType<FrozenSet<string>>(UserAuthority.Empty.Permissions, exactMatch: false);
    }

    [Fact]
    public async Task RoleNameCollision_OnlyAssignedRoleIdContributes()
    {
        // Same name and case-variant name roles carry rank, the operator flags and claims the user
        // was never assigned. A join by name would leak all of them; the join by id leaks none.
        var assigned = TestRoles.SeedAssigned(_dbContext, _userId, "Ops", AppPermissions.Users.ViewPii);

        var caseVariant = TestRoles.Seed(_dbContext, "OPS");
        caseVariant.Scope = RoleScope.Platform;
        caseVariant.GrantsAllPermissions = true;
        caseVariant.Rank = 300;
        var sameName = TestRoles.Seed(_dbContext, "Ops");
        _dbContext.RoleClaims.Add(new IdentityRoleClaim<Guid>
        {
            RoleId = sameName.Id,
            ClaimType = AppPermissions.ClaimType,
            ClaimValue = AppPermissions.Users.Manage
        });
        await _dbContext.SaveChangesAsync();

        var authority = await _sut.ResolveAsync(_userId, TenantScope.SingleTenant);

        // The unassigned "Ops" shares the name, so only the id proves which role contributed
        Assert.Equal([assigned.Id], authority.RoleIds);
        Assert.Equal(["Ops"], authority.RoleNames);
        Assert.Equal([AppPermissions.Users.ViewPii], authority.Permissions);
        Assert.Equal(0, authority.HierarchyRank);
    }
}
