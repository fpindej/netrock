using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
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
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Caching.Extensions;
using MyProject.Infrastructure.Caching.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Pins that <see cref="UserService.GetCurrentUserAsync"/> caches only stable account data and
/// resolves only platform roles and platform permissions fresh on every call, never the wildcard, a
/// tenant-scope role or its permissions. The cache is the real one built by
/// <see cref="ServiceCollectionExtensions.AddCaching"/>, so entries round-trip through the HybridCache
/// serializer exactly as in production. Authority changes are written straight to the database without
/// any cache eviction, which is what a missed or out-of-order eviction, or an entry another replica
/// wrote to a shared cache, looks like to a reader.
/// </summary>
public sealed class CurrentUserCacheTests : IDisposable
{
    private const string AuditorRoleName = "Auditor";
    private const string ProvisionerRoleName = "Provisioner";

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
        var provisioner = SeedPlatformRole(ProvisionerRoleName, AppPermissions.Workspaces.Manage);
        Assign(provisioner);
        var sut = CreateSut(_cache);

        var warm = await sut.GetCurrentUserAsync();
        Grant(provisioner, AppPermissions.AssistantSettings.Manage);
        var hit = await sut.GetCurrentUserAsync();

        Assert.Equal([AppPermissions.Workspaces.Manage], warm.Value.Permissions);
        Assert.Equal(
            new[] { AppPermissions.AssistantSettings.Manage, AppPermissions.Workspaces.Manage }.Order(StringComparer.Ordinal),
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

        Assert.Equal(AppPermissions.Platform.Order(StringComparer.Ordinal), warm.Value.Permissions.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(AppPermissions.Wildcard, warm.Value.Permissions);
        Assert.Equal([AppRoles.Superuser], warm.Value.Roles);
        Assert.Empty(hit.Value.Permissions);
        Assert.Empty(hit.Value.Roles);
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
    public async Task GetCurrentUser_TenantScopeRole_ContributesNoRoleOrPermission()
    {
        Assign(SeedRole(AuditorRoleName, AppPermissions.Users.View, AppPermissions.Roles.View));
        Assign(SeedRole(AppRoles.Admin));

        var result = await CreateSut(_cache).GetCurrentUserAsync();

        Assert.True(result.IsSuccess);
        Assert.Empty(result.Value.Roles);
        Assert.Empty(result.Value.Permissions);
    }

    [Fact]
    public async Task GetCurrentUser_PlatformAndTenantRoles_ExposesOnlyPlatformAuthority()
    {
        // A tenant-scope permission stored on a platform role is not effective there, and a tenant role held
        // alongside contributes nothing.
        Assign(SeedPlatformRole(ProvisionerRoleName, AppPermissions.Workspaces.Manage, AppPermissions.Users.Manage));
        Assign(SeedRole(AuditorRoleName, AppPermissions.Users.View));

        var result = await CreateSut(_cache).GetCurrentUserAsync();

        Assert.Equal([ProvisionerRoleName], result.Value.Roles);
        Assert.Equal([AppPermissions.Workspaces.Manage], result.Value.Permissions);
    }

    [Fact]
    public async Task GetCurrentUser_ResolvesPlatformAuthorityOnly_NeverTheScopedResolver()
    {
        var resolver = Substitute.For<IRoleAuthorityResolver>();
        resolver.ResolvePlatformAsync(_user.Id, Arg.Any<CancellationToken>())
            .Returns(UserAuthority.Empty);
        var sut = CreateSut(_cache, resolver);

        await sut.GetCurrentUserAsync();
        await sut.GetCurrentUserAsync();

        await resolver.Received(2).ResolvePlatformAsync(_user.Id, Arg.Any<CancellationToken>());
        await resolver.DidNotReceiveWithAnyArgs().ResolveAsync(default, default, default);
    }

    [Fact]
    public async Task GetCurrentUser_ResolverReturnsWildcardOrTenantPermission_ExposesNeither()
    {
        // Fail closed even if the resolver contract were ever broken: only defined platform permissions leave.
        var resolver = Substitute.For<IRoleAuthorityResolver>();
        resolver.ResolvePlatformAsync(_user.Id, Arg.Any<CancellationToken>())
            .Returns(new UserAuthority([], [AppRoles.Superuser], 300,
                new HashSet<string>(StringComparer.Ordinal)
                {
                    AppPermissions.Wildcard, AppPermissions.Users.View, "unknown.permission",
                    AppPermissions.Workspaces.Manage
                }));

        var result = await CreateSut(_cache, resolver).GetCurrentUserAsync();

        Assert.Equal([AppPermissions.Workspaces.Manage], result.Value.Permissions);
    }

    [Fact]
    public async Task GetCurrentUser_EntryWithAuthorityFromAnotherReplica_ServesOnlyDatabaseAuthority()
    {
        // Regression pin for a deployment that adds a shared second-level cache (the template registers only
        // the in-process level): an entry another replica wrote under the current key with roles and permissions
        // next to the account fields is read, as the account name it carries shows, but its authority never is.
        var shared = new SharedSecondLevelCache();
        await using var otherReplica = BuildCacheProvider(enabled: true, shared);
        await using var thisReplica = BuildCacheProvider(enabled: true, shared);
        var stale = new ReplicaUserEntry(_user.Id, "replica@example.com", "Ada", "Lovelace", null, null, false,
            true, false, [], true, [AppRoles.Superuser, AppRoles.Admin], [AppPermissions.Wildcard, .. AppPermissions.All]);
        await otherReplica.GetRequiredService<HybridCache>().SetAsync(CacheKeys.User(_user.Id), stale);
        var sut = CreateSut(thisReplica.GetRequiredService<HybridCache>());

        var result = await sut.GetCurrentUserAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal("replica@example.com", result.Value.UserName);
        Assert.Empty(result.Value.Roles);
        Assert.Empty(result.Value.Permissions);
        await _userManager.DidNotReceive().FindByIdAsync(Arg.Any<string>());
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
        Assert.Empty(resolver.ReceivedCalls());
    }

    [Fact]
    public async Task GetCurrentUser_CachingDisabled_LoadsAccountAndAuthorityOnEveryCall()
    {
        using var disabledProvider = BuildCacheProvider(enabled: false);
        var disabled = disabledProvider.GetRequiredService<HybridCache>();
        var provisioner = SeedPlatformRole(ProvisionerRoleName, AppPermissions.Workspaces.Manage);
        Assign(provisioner);
        var sut = CreateSut(disabled);

        await sut.GetCurrentUserAsync();
        Grant(provisioner, AppPermissions.AssistantSettings.Manage);
        var second = await sut.GetCurrentUserAsync();

        Assert.IsType<NoOpHybridCache>(disabled);
        Assert.Contains(AppPermissions.AssistantSettings.Manage, second.Value.Permissions);
        await _userManager.Received(2).FindByIdAsync(_user.Id.ToString());
    }

    private static ServiceProvider BuildCacheProvider(bool enabled, IDistributedCache? secondLevel = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Caching:Enabled"] = enabled ? "true" : "false"
            })
            .Build();

        var services = new ServiceCollection();
        if (secondLevel is not null)
        {
            services.AddSingleton(secondLevel);
        }

        return services.AddCaching(configuration).BuildServiceProvider();
    }

    private UserService CreateSut(HybridCache cache, IRoleAuthorityResolver? resolver = null) =>
        new(_userManager, _userContext, cache, _dbContext, Substitute.For<ICookieService>(),
            Substitute.For<IAuditService>(), Substitute.For<IFileStorageService>(),
            Substitute.For<IImageProcessingService>(), resolver ?? new RoleAuthorityResolver(_dbContext),
            new PlatformOperatorGuard(_dbContext), TimeProvider.System, Substitute.For<ILogger<UserService>>());

    private ApplicationRole SeedRole(string name, params string[] permissions)
    {
        var role = TestRoles.Create(name);
        _dbContext.Roles.Add(role);
        _dbContext.SaveChanges();
        Grant(role, permissions);
        return role;
    }

    private ApplicationRole SeedPlatformRole(string name, params string[] permissions)
    {
        var role = TestRoles.Create(name);
        role.Scope = RoleScope.Platform;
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

    /// <summary>An account entry another replica wrote with authority stored next to the account fields.</summary>
    private sealed record ReplicaUserEntry(
        Guid Id,
        string UserName,
        string? FirstName,
        string? LastName,
        string? PhoneNumber,
        string? Bio,
        bool HasAvatar,
        bool IsEmailConfirmed,
        bool IsTwoFactorEnabled,
        string[] LinkedProviders,
        bool HasPassword,
        string[] Roles,
        string[] Permissions);

    /// <summary>
    /// A second-level cache shared by two cache providers. HybridCache ignores
    /// <see cref="MemoryDistributedCache"/> itself as redundant with its first level, so this wraps one.
    /// </summary>
    private sealed class SharedSecondLevelCache : IDistributedCache
    {
        private readonly MemoryDistributedCache _inner =
            new(Microsoft.Extensions.Options.Options.Create(new MemoryDistributedCacheOptions()));

        public byte[]? Get(string key) => _inner.Get(key);

        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => _inner.GetAsync(key, token);

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => _inner.Set(key, value, options);

        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options,
            CancellationToken token = default) => _inner.SetAsync(key, value, options, token);

        public void Refresh(string key) => _inner.Refresh(key);

        public Task RefreshAsync(string key, CancellationToken token = default) => _inner.RefreshAsync(key, token);

        public void Remove(string key) => _inner.Remove(key);

        public Task RemoveAsync(string key, CancellationToken token = default) => _inner.RemoveAsync(key, token);
    }
}
