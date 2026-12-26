using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MyProject.Application.Caching.Constants;
using MyProject.Application.Cookies;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Application.Features.Avatar;
using MyProject.Application.Features.FileStorage;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Caching.Extensions;
using MyProject.Infrastructure.Caching.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Pins that <see cref="UserService.GetCurrentUserAsync"/> caches only stable account data and
/// resolves roles and permissions fresh on every call, in the caller's own tenant scope. The
/// cache is the real one built by <see cref="ServiceCollectionExtensions.AddCaching"/>, so entries
/// round-trip through the HybridCache serializer exactly as in production. Authority changes are
/// written straight to the database without any cache eviction, which is what a missed or
/// out-of-order eviction looks like to a reader.
/// </summary>
public sealed class CurrentUserCacheTests : IDisposable
{
    private const string AuditorRoleName = "Auditor";

    private readonly MyProjectDbContext _dbContext = TestDbContextFactory.Create();
    private readonly UserManager<ApplicationUser> _userManager = IdentityMockHelpers.CreateMockUserManager();
    private readonly IUserContext _userContext = Substitute.For<IUserContext>();
    private readonly ServiceProvider _cacheProvider = BuildCacheProvider(enabled: true);
    private readonly HybridCache _cache;
    private readonly ApplicationUser _user;

    public CurrentUserCacheTests()
    {
        _cache = _cacheProvider.GetRequiredService<HybridCache>();
        _user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = "cached@example.com",
            FirstName = "Ada",
            LastName = "Lovelace",
            PhoneNumber = "+420123456789",
            Bio = "Analyst",
            HasAvatar = true,
            EmailConfirmed = true,
            TwoFactorEnabled = true,
            SecurityStamp = "stamp"
        };
        _userContext.UserId.Returns(_user.Id);
        _userManager.FindByIdAsync(_user.Id.ToString()).Returns(_user);
        _userManager.GetLoginsAsync(_user).Returns(new List<UserLoginInfo>
        {
            new("Google", "google-key", "Google"),
            new("GitHub", "github-key", "GitHub")
        });
        _userManager.HasPasswordAsync(_user).Returns(false);
    }

    public void Dispose()
    {
        _cacheProvider.Dispose();
        _dbContext.Dispose();
        _userManager.Dispose();
    }

    [Fact]
    public async Task GetCurrentUser_WarmCacheRolePermissionsChanged_ReturnsFreshPermissions()
    {
        var auditor = SeedRole(AuditorRoleName, AppPermissions.Users.View);
        Assign(auditor);
        var sut = CreateSut(_cache);

        var warm = await sut.GetCurrentUserAsync();
        Grant(auditor, AppPermissions.Users.Manage);
        var hit = await sut.GetCurrentUserAsync();

        Assert.Equal([AppPermissions.Users.View], warm.Value.Permissions);
        Assert.Equal(
            new[] { AppPermissions.Users.Manage, AppPermissions.Users.View }.Order(StringComparer.Ordinal),
            hit.Value.Permissions.Order(StringComparer.Ordinal));
        await _userManager.Received(1).FindByIdAsync(_user.Id.ToString());
    }

    [Fact]
    public async Task GetCurrentUser_WarmCachePlatformOperatorDemoted_DropsOperatorAuthority()
    {
        var superuser = SeedRole(AppRoles.Superuser);
        var userRole = SeedRole(AppRoles.User);
        Assign(superuser);
        var sut = CreateSut(_cache);

        var warm = await sut.GetCurrentUserAsync();
        Unassign(superuser);
        Assign(userRole);
        var hit = await sut.GetCurrentUserAsync();

        Assert.Equal(AppPermissions.All.Order(StringComparer.Ordinal), warm.Value.Permissions.Order(StringComparer.Ordinal));
        Assert.Equal([AppRoles.Superuser], warm.Value.Roles);
        Assert.Empty(hit.Value.Permissions);
        Assert.Equal([AppRoles.User], hit.Value.Roles);
        await _userManager.Received(1).FindByIdAsync(_user.Id.ToString());
    }

    [Fact]
    public async Task GetCurrentUser_CacheHit_ReturnsEveryAccountFieldAfterSerialization()
    {
        var sut = CreateSut(_cache);

        await sut.GetCurrentUserAsync();
        var hit = await sut.GetCurrentUserAsync();

        Assert.True(hit.IsSuccess);
        var output = hit.Value;
        Assert.Equal(_user.Id, output.Id);
        Assert.Equal("cached@example.com", output.UserName);
        Assert.Equal("cached@example.com", output.Email);
        Assert.Equal("Ada", output.FirstName);
        Assert.Equal("Lovelace", output.LastName);
        Assert.Equal("+420123456789", output.PhoneNumber);
        Assert.Equal("Analyst", output.Bio);
        Assert.True(output.HasAvatar);
        Assert.True(output.IsEmailConfirmed);
        Assert.True(output.IsTwoFactorEnabled);
        Assert.Equal(["Google", "GitHub"], output.LinkedProviders);
        Assert.False(output.HasPassword);
        Assert.Empty(output.Roles);
        Assert.Empty(output.Permissions);
        await _userManager.Received(1).FindByIdAsync(_user.Id.ToString());
        await _userManager.Received(1).GetLoginsAsync(_user);
        await _userManager.Received(1).HasPasswordAsync(_user);
    }

    [Fact]
    public async Task GetCurrentUser_WarmedInAnotherScope_ResolvesAuthorityInCallerScope()
    {
        Assign(SeedRole(AuditorRoleName, AppPermissions.Users.View));
        var unresolved = Substitute.For<ITenantContext>();
        unresolved.Current.Returns(default(TenantScope));

        var warm = await CreateSut(_cache).GetCurrentUserAsync();
        var hit = await CreateSut(_cache, unresolved).GetCurrentUserAsync();

        Assert.Equal([AppPermissions.Users.View], warm.Value.Permissions);
        Assert.True(hit.IsSuccess);
        Assert.Empty(hit.Value.Roles);
        Assert.Empty(hit.Value.Permissions);
        await _userManager.Received(1).FindByIdAsync(_user.Id.ToString());
    }

    [Fact]
    public async Task GetCurrentUser_LegacyEntryUnderPreviousKey_IsIgnored()
    {
        // Before authority was split out, the whole UserOutput, roles and permissions included,
        // was cached under user:{id}. A leftover entry, as a shared second-level cache could still
        // hold during a rolling deploy, must never be read back.
        var legacy = new UserOutput(_user.Id, "stale@example.com", "Stale", null, null, null, false,
            [AppRoles.Superuser], AppPermissions.All);
        await _cache.SetAsync($"user:{_user.Id}", legacy);
        var sut = CreateSut(_cache);

        var result = await sut.GetCurrentUserAsync();

        Assert.NotEqual($"user:{_user.Id}", CacheKeys.User(_user.Id));
        Assert.Equal("cached@example.com", result.Value.UserName);
        Assert.Empty(result.Value.Roles);
        Assert.Empty(result.Value.Permissions);
    }

    [Fact]
    public async Task GetCurrentUser_EvictedAfterWarm_ReloadsAccount()
    {
        var sut = CreateSut(_cache);

        await sut.GetCurrentUserAsync();
        await _cache.RemoveAsync(CacheKeys.User(_user.Id));
        await sut.GetCurrentUserAsync();

        await _userManager.Received(2).FindByIdAsync(_user.Id.ToString());
    }

    [Fact]
    public async Task GetCurrentUser_UserMissing_DoesNotResolveAuthority()
    {
        _userManager.FindByIdAsync(_user.Id.ToString()).Returns((ApplicationUser?)null);
        var resolver = Substitute.For<IRoleAuthorityResolver>();
        var sut = CreateSut(_cache, resolver: resolver);

        var first = await sut.GetCurrentUserAsync();
        var second = await sut.GetCurrentUserAsync();

        Assert.Equal(ErrorMessages.User.NotFound, first.Error);
        Assert.Equal(ErrorMessages.User.NotFound, second.Error);
        await resolver.DidNotReceiveWithAnyArgs().ResolveAsync(default, default, default);
    }

    [Fact]
    public async Task GetCurrentUser_CachingDisabled_LoadsAccountAndAuthorityOnEveryCall()
    {
        using var disabledProvider = BuildCacheProvider(enabled: false);
        var disabled = disabledProvider.GetRequiredService<HybridCache>();
        var auditor = SeedRole(AuditorRoleName, AppPermissions.Users.View);
        Assign(auditor);
        var sut = CreateSut(disabled);

        await sut.GetCurrentUserAsync();
        Grant(auditor, AppPermissions.Users.Manage);
        var second = await sut.GetCurrentUserAsync();

        Assert.IsType<NoOpHybridCache>(disabled);
        Assert.Contains(AppPermissions.Users.Manage, second.Value.Permissions);
        await _userManager.Received(2).FindByIdAsync(_user.Id.ToString());
    }

    private static ServiceProvider BuildCacheProvider(bool enabled)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Caching:Enabled"] = enabled ? "true" : "false"
            })
            .Build();

        return new ServiceCollection().AddCaching(configuration).BuildServiceProvider();
    }

    private UserService CreateSut(HybridCache cache, ITenantContext? tenantContext = null,
        IRoleAuthorityResolver? resolver = null) =>
        new(_userManager, _userContext, cache, _dbContext, Substitute.For<ICookieService>(),
            Substitute.For<IAuditService>(), Substitute.For<IFileStorageService>(),
            Substitute.For<IImageProcessingService>(), resolver ?? new RoleAuthorityResolver(_dbContext),
            tenantContext ?? new TenantContext(), new PlatformOperatorGuard(_dbContext),
            TimeProvider.System, Substitute.For<ILogger<UserService>>());

    private ApplicationRole SeedRole(string name, params string[] permissions)
    {
        var role = TestRoles.Create(name);
        _dbContext.Roles.Add(role);
        _dbContext.SaveChanges();
        Grant(role, permissions);
        return role;
    }

    private void Grant(ApplicationRole role, params string[] permissions)
    {
        foreach (var permission in permissions)
        {
            _dbContext.RoleClaims.Add(new IdentityRoleClaim<Guid>
            {
                RoleId = role.Id,
                ClaimType = AppPermissions.ClaimType,
                ClaimValue = permission
            });
        }

        _dbContext.SaveChanges();
    }

    private void Assign(ApplicationRole role)
    {
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _user.Id, RoleId = role.Id });
        _dbContext.SaveChanges();
    }

    private void Unassign(ApplicationRole role)
    {
        var assignment = _dbContext.UserRoles.Single(ur => ur.UserId == _user.Id && ur.RoleId == role.Id);
        _dbContext.UserRoles.Remove(assignment);
        _dbContext.SaveChanges();
    }
}
