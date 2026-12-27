using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Caching.Constants;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Application.Identity.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Admin.Services;
using MyProject.Infrastructure.Features.Audit.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;
using MyProject.Infrastructure.Identity.Services;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Platform role CRUD and permission management. The role manager is mocked for role lookups and the
/// authority checks' claim reads, while set-permissions writes through the InMemory context (a
/// shared store, so a second context can emulate a concurrent request); roles set up here are
/// persisted with the same claims the mock returns.
/// <para>
/// Every role is a platform role (<see cref="PlatformFixtures"/>) and the caller's authority is
/// their platform authority. Legacy tenant-scope rows are set up explicitly and must read as not found.
/// </para>
/// </summary>
public class RoleManagementServiceTests : IDisposable
{
    private const string OriginalStamp = "original-stamp";

    private readonly InMemoryDatabaseRoot _databaseRoot = new();
    private readonly string _databaseName = Guid.NewGuid().ToString();
    private readonly ConcurrentUserWriteInterceptor _concurrentUserWrites = new();
    private readonly RoleManager<ApplicationRole> _roleManager;
    private readonly HybridCache _hybridCache;
    private readonly IAuditService _auditService;
    private readonly MyProjectDbContext _dbContext;
    private readonly RoleManagementService _sut;

    public RoleManagementServiceTests()
    {
        _roleManager = IdentityMockHelpers.CreateMockRoleManager();
        _hybridCache = Substitute.For<HybridCache>();
        _dbContext = TestDbContextFactory.Create(_databaseName, _databaseRoot, _concurrentUserWrites);
        _auditService = Substitute.For<IAuditService>();
        _sut = CreateService(_auditService);

        // Every role mutation requires the caller to hold platform.roles.manage. A rank-0 role grants it
        // without adding hierarchy authority, so each test sets the caller's rank and other grants itself.
        _roleManagerGrant = PlatformFixtures.SeedAssigned(_dbContext, _callerId, "RoleEditor",
            AppPermissions.PlatformRoles.Manage);
    }

    /// <summary>The caller's rank-0 role granting only <c>platform.roles.manage</c>, seeded for every test.</summary>
    private readonly ApplicationRole _roleManagerGrant;

    private readonly Guid _callerId = Guid.NewGuid();

    private readonly CapturingLogger<RoleManagementService> _logger = new();

    /// <summary>
    /// Creates the service over the shared role manager, context, cache and logger, recording audit
    /// events through <paramref name="auditService"/>; the caller's platform authority is resolved
    /// from the shared context.
    /// </summary>
    private RoleManagementService CreateService(IAuditService auditService)
        => new(
            _roleManager, _dbContext, _hybridCache, auditService,
            new PermissionEscalationGuard(),
            new RoleAuthorityResolver(_dbContext), TimeProvider.System, _logger);

    /// <summary>Assigns the caller a custom platform role named Admin (rank 200) with the given permissions.</summary>
    private ApplicationRole SeedCallerAsAdmin(params string[] permissions)
        => PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Admin, permissions);

    /// <summary>Assigns the caller a custom platform role named User (rank 100) with the given permissions.</summary>
    private ApplicationRole SeedCallerAsUser(params string[] permissions)
        => PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.User, permissions);

    /// <summary>Sets up a rank-0 custom role with the given stored permission claims (see <see cref="SetupRole"/>).</summary>
    private ApplicationRole SetupCustomRole(params string[] permissions)
        => SetupRole(PlatformFixtures.Create("CustomRole"), permissions);

    /// <summary>
    /// Sets up a rank-0 platform-operator custom role (platform scope, <c>GrantsAllPermissions</c>)
    /// with no stored permission claims, not assigned to the caller. The API cannot create this
    /// shape (scope and <c>GrantsAllPermissions</c> are seed-only), but it ranks below every system
    /// role, so only the wildcard it grants protects it.
    /// </summary>
    private ApplicationRole SetupPlatformOperatorCustomRole()
    {
        var role = PlatformFixtures.Create("Root");
        role.Scope = RoleScope.Platform;
        role.GrantsAllPermissions = true;
        return SetupRole(role);
    }

    /// <summary>
    /// Sets up a stored legacy tenant-scope role flagged <c>GrantsAllPermissions</c> with the given
    /// stored claims, visible to the role manager. The platform role API treats it as not found.
    /// </summary>
    private ApplicationRole SetupLegacyTenantRole(params string[] permissions)
    {
        var role = PlatformFixtures.LegacyTenantRole("Root");
        role.GrantsAllPermissions = true;
        return SetupRole(role, permissions);
    }

    /// <summary>A system platform role other than the operator, at the given rank (a future built-in).</summary>
    private static ApplicationRole SystemPlatformRole(string name, int rank)
    {
        var role = PlatformFixtures.Create(name);
        role.IsSystem = true;
        role.Rank = rank;
        return role;
    }

    /// <summary>
    /// Persists the role with the given permission claims (which set-permissions replaces) and
    /// makes the role manager return it with the same claims (which the authority checks read).
    /// </summary>
    private ApplicationRole SetupRole(ApplicationRole role, params string[] permissions)
    {
        _dbContext.Roles.Add(role);
        _dbContext.RoleClaims.AddRange(permissions.Select(permission => new IdentityRoleClaim<Guid>
        {
            RoleId = role.Id,
            ClaimType = AppPermissions.ClaimType,
            ClaimValue = permission
        }));
        _dbContext.SaveChanges();

        _roleManager.FindByIdAsync(role.Id.ToString()).Returns(role);
        SetupClaims(role, permissions);
        return role;
    }

    private void SetupClaims(ApplicationRole role, params string[] permissions)
    {
        _roleManager.GetClaimsAsync(role).Returns(
            permissions.Select(p => new Claim(AppPermissions.ClaimType, p)).ToList());
    }

    /// <summary>Persists a user with known stamps, assigned the given roles.</summary>
    private Guid AddUser(params Guid[] roleIds)
    {
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = $"{Guid.NewGuid():N}@example.com",
            SecurityStamp = OriginalStamp,
            ConcurrencyStamp = OriginalStamp
        };
        _dbContext.Users.Add(user);
        _dbContext.UserRoles.AddRange(roleIds.Select(roleId =>
            new IdentityUserRole<Guid> { UserId = user.Id, RoleId = roleId }));
        _dbContext.SaveChanges();
        return user.Id;
    }

    /// <summary>Reads persisted state through a fresh context on the shared store.</summary>
    private T Read<T>(Func<MyProjectDbContext, T> read)
    {
        using var context = TestDbContextFactory.Create(_databaseName, _databaseRoot);
        return read(context);
    }

    /// <summary>The role's stored permission claim values, duplicates included, in ordinal order.</summary>
    private IReadOnlyList<string> StoredPermissionsOf(Guid roleId) => Read(c => c.RoleClaims
        .Where(rc => rc.RoleId == roleId && rc.ClaimType == AppPermissions.ClaimType)
        .Select(rc => rc.ClaimValue!)
        .AsEnumerable()
        .Order(StringComparer.Ordinal)
        .ToList());

    private ApplicationUser ReadUser(Guid userId) => Read(c => c.Users.AsNoTracking().Single(u => u.Id == userId));

    /// <summary>
    /// A failed sign-in of the user committed by another request: it bumps the failed-access count
    /// and, like every Identity user update, the concurrency stamp.
    /// </summary>
    private async Task ConcurrentlyFailSignIn(Guid userId)
    {
        await using var other = TestDbContextFactory.Create(_databaseName, _databaseRoot);
        var user = await other.Users.SingleAsync(u => u.Id == userId);
        user.AccessFailedCount++;
        user.ConcurrencyStamp = Guid.NewGuid().ToString();
        await other.SaveChangesAsync();
    }

    private void AssertRotated(Guid userId)
    {
        var user = ReadUser(userId);
        Assert.NotEqual(OriginalStamp, user.SecurityStamp);
        Assert.NotEqual(OriginalStamp, user.ConcurrencyStamp);
    }

    private void AssertNotRotated(Guid userId) => Assert.Equal(OriginalStamp, ReadUser(userId).SecurityStamp);

    /// <summary>Asserts both cache entries of the user were evicted once, with a non-cancellable token.</summary>
    private async Task AssertEvicted(Guid userId)
    {
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.SecurityStamp(userId), CancellationToken.None);
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.User(userId), CancellationToken.None);
    }

    private async Task AssertNotEvicted(Guid userId)
    {
        await _hybridCache.DidNotReceive().RemoveAsync(CacheKeys.SecurityStamp(userId), Arg.Any<CancellationToken>());
        await _hybridCache.DidNotReceive().RemoveAsync(CacheKeys.User(userId), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Asserts that nothing was audited: no event logged after a commit and none committed with a
    /// permission or placement change.
    /// </summary>
    private async Task AssertNotAudited()
    {
        await _auditService.DidNotReceive().LogAsync(Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<string?>(),
            Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        Assert.Empty(Read(c => c.AuditEvents.AsNoTracking().ToList()));
    }

    /// <summary>
    /// Asserts the one audit event committed with a permission change: the caller as the actor, the role
    /// as the target and the exact metadata JSON. Nothing is logged after the commit.
    /// </summary>
    private async Task AssertCommittedAuditByCaller(string action, Guid roleId, string expectedMetadata)
    {
        var auditEvent = Assert.Single(Read(c => c.AuditEvents.AsNoTracking().ToList()));
        Assert.Equal((action, _callerId, AuditTargetTypes.Role, roleId, expectedMetadata),
            (auditEvent.Action, auditEvent.UserId, auditEvent.TargetEntityType, auditEvent.TargetEntityId,
                auditEvent.Metadata));
        await _auditService.DidNotReceive().LogAsync(Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<string?>(),
            Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Removes the caller's rank-0 <c>platform.roles.manage</c> grant, for tests of a caller without it.
    /// </summary>
    private void RevokeRoleManagementGrant()
    {
        _dbContext.Roles.Remove(_roleManagerGrant);
        _dbContext.SaveChanges();
    }

    /// <summary>
    /// Asserts one audit event for the role, recorded with the caller as the actor and the exact
    /// metadata JSON (the role name under <c>role</c>, which the frontend renders as "Role: X").
    /// </summary>
    private Task AssertAuditedByCaller(string action, Guid roleId, string expectedMetadata)
        => _auditService.Received(1).LogAsync(
            action,
            userId: _callerId,
            targetEntityType: AuditTargetTypes.Role,
            targetEntityId: roleId,
            metadata: expectedMetadata,
            ct: Arg.Any<CancellationToken>());

    public void Dispose()
    {
        _dbContext.Dispose();
    }

    #region CreateRole

    [Fact]
    public async Task CreateRole_ValidInput_ReturnsSuccessAndRecordsActor()
    {
        var input = new CreateRoleInput("CustomRole", "A custom role", 0);
        _roleManager.FindByNameAsync("CustomRole").Returns((ApplicationRole?)null);
        _roleManager.CreateAsync(Arg.Any<ApplicationRole>())
            .Returns(IdentityResult.Success);

        var result = await _sut.CreateRoleAsync(input, _callerId);

        Assert.True(result.IsSuccess);
        await AssertAuditedByCaller(AuditActions.AdminCreateRole, result.Value, """{"role":"CustomRole","authorityScope":"platform"}""");
        // The audit event keeps the requested name; the application log identifies the role by ID
        AssertLogged(LogLevel.Information, result.Value.ToString());
        AssertNotLogged("CustomRole");
    }

    [Fact]
    public async Task CreateRole_IdentityFailure_LogsTheCodesWithoutTheRequestedName()
    {
        _roleManager.FindByNameAsync("CustomRole").Returns((ApplicationRole?)null);
        _roleManager.CreateAsync(Arg.Any<ApplicationRole>())
            .Returns(IdentityResult.Failed(new IdentityError
            {
                Code = "InvalidRoleName",
                Description = "Role name 'CustomRole' is invalid."
            }));

        var result = await _sut.CreateRoleAsync(new CreateRoleInput("CustomRole", null, 0), _callerId);

        Assert.Equal(ErrorMessages.Roles.CreateFailed, result.Error);
        AssertLogged(LogLevel.Warning, $"'{_callerId}': InvalidRoleName");
        AssertNotLogged("CustomRole");
    }

    [Fact]
    public async Task CreateRole_CustomRole_IsAlwaysPlatformScope()
    {
        var input = new CreateRoleInput("CustomRole", null, 0);
        _roleManager.FindByNameAsync("CustomRole").Returns((ApplicationRole?)null);
        _roleManager.CreateAsync(Arg.Any<ApplicationRole>())
            .Returns(IdentityResult.Success);

        var result = await _sut.CreateRoleAsync(input, _callerId);

        Assert.True(result.IsSuccess);
        await _roleManager.Received(1).CreateAsync(Arg.Is<ApplicationRole>(r =>
            r.Name == "CustomRole" && r.Scope == RoleScope.Platform && !r.GrantsAllPermissions && !r.IsSystem));
    }

    [Fact]
    public async Task CreateRole_DuplicateName_ReturnsFailure()
    {
        var input = new CreateRoleInput("ExistingRole", null, 0);
        _roleManager.FindByNameAsync("ExistingRole")
            .Returns(new ApplicationRole { Name = "ExistingRole" });

        var result = await _sut.CreateRoleAsync(input, _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.RoleNameTaken, result.Error);
    }

    [Theory]
    [InlineData("User")]
    [InlineData("Admin")]
    [InlineData("Superuser")]
    public async Task CreateRole_AnySystemRoleName_ReturnsFailure(string systemName)
    {
        var input = new CreateRoleInput(systemName, null, 0);

        var result = await _sut.CreateRoleAsync(input, _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.SystemRoleNameReserved, result.Error);
    }

    #endregion

    #region UpdateRole

    [Fact]
    public async Task UpdateRole_CustomRoleByHigherRankHoldingAll_SucceedsAndRecordsActor()
    {
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View);
        var role = SetupCustomRole(AppPermissions.PlatformUsers.View);
        _roleManager.FindByNameAsync("NewName").Returns((ApplicationRole?)null);
        _roleManager.UpdateAsync(role).Returns(IdentityResult.Success);

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput("NewName", null, null), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal("NewName", role.Name);
        await AssertAuditedByCaller(AuditActions.AdminUpdateRole, role.Id,
            """{"role":"NewName","previousName":"CustomRole","authorityScope":"platform"}""");
    }

    [Fact]
    public async Task UpdateRole_CustomRoleWithUnheldPermission_ReturnsForbidden()
    {
        // Rank alone passes (200 > 0); the role grants platform.users.manage, which the caller lacks
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View);
        var role = SetupCustomRole(AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage);

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput("NewName", null, null), _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.TargetPermissionsUnheld, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await _roleManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationRole>());
    }

    [Fact]
    public async Task UpdateRole_CallerWithoutRoles_ReturnsRankInsufficient()
    {
        var role = SetupCustomRole();

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput("NewName", null, null), _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
        Assert.Equal(ErrorType.Validation, result.ErrorType);
        await _roleManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationRole>());
    }

    [Fact]
    public async Task UpdateRole_DescriptionOfOwnRoleAtTopRank_IsExempt()
    {
        // Admin cannot manage Admin (equal rank), but may document a role they hold
        var adminRole = SeedCallerAsAdmin(AppPermissions.PlatformUsers.View);
        _roleManager.FindByIdAsync(adminRole.Id.ToString()).Returns(adminRole);
        _roleManager.UpdateAsync(adminRole).Returns(IdentityResult.Success);

        var result = await _sut.UpdateRoleAsync(adminRole.Id,
            new UpdateRoleInput(AppRoles.Admin, "New description", null), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal("New description", adminRole.Description);
        // An API client may resend the unchanged name (the frontend editor sends null when the
        // name is read-only); an unchanged name is not a rename, so no previousName is recorded
        await AssertAuditedByCaller(AuditActions.AdminUpdateRole, adminRole.Id, """{"role":"Admin","authorityScope":"platform"}""");
    }

    [Fact]
    public async Task UpdateRole_SuperuserEditsSuperuserDescription_IsExempt()
    {
        var superuserRole = PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        _roleManager.FindByIdAsync(superuserRole.Id.ToString()).Returns(superuserRole);
        _roleManager.UpdateAsync(superuserRole).Returns(IdentityResult.Success);

        var result = await _sut.UpdateRoleAsync(superuserRole.Id,
            new UpdateRoleInput(null, "Platform operators", null), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal("Platform operators", superuserRole.Description);
        await AssertAuditedByCaller(AuditActions.AdminUpdateRole, superuserRole.Id, """{"role":"Superuser","authorityScope":"platform"}""");
    }

    [Fact]
    public async Task UpdateRole_DescriptionOfUnheldRoleAtCallerRank_ReturnsRankInsufficient()
    {
        // The exemption is for held roles only
        SeedCallerAsAdmin();
        var otherAdminRole = PlatformFixtures.Create(AppRoles.Admin);
        _roleManager.FindByIdAsync(otherAdminRole.Id.ToString()).Returns(otherAdminRole);

        var result = await _sut.UpdateRoleAsync(otherAdminRole.Id,
            new UpdateRoleInput(null, "New description", null), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
        await _roleManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationRole>());
    }

    [Fact]
    public async Task UpdateRole_RenameOfHeldRole_IsNotExempt()
    {
        // A rank-0 caller holding the custom role may edit its description but not rename it
        var customRole = PlatformFixtures.SeedAssigned(_dbContext, _callerId, "Ops", AppPermissions.PlatformUsers.View);
        _roleManager.FindByIdAsync(customRole.Id.ToString()).Returns(customRole);
        _roleManager.UpdateAsync(customRole).Returns(IdentityResult.Success);

        var rename = await _sut.UpdateRoleAsync(customRole.Id, new UpdateRoleInput("Renamed", null, null), _callerId);
        var describe = await _sut.UpdateRoleAsync(customRole.Id, new UpdateRoleInput(null, "Ops team", null), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankInsufficient, rename.Error);
        Assert.True(describe.IsSuccess);
    }

    [Fact]
    public async Task UpdateRole_SuperuserEditsAdminRole_Succeeds()
    {
        PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        var adminRole = PlatformFixtures.Create(AppRoles.Admin);
        _roleManager.FindByIdAsync(adminRole.Id.ToString()).Returns(adminRole);
        SetupClaims(adminRole, AppPermissions.PlatformUsers.View, AppPermissions.PlatformRoles.Manage);
        _roleManager.UpdateAsync(adminRole).Returns(IdentityResult.Success);

        var result = await _sut.UpdateRoleAsync(adminRole.Id, new UpdateRoleInput(null, "Admins", null), _callerId);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task UpdateRole_SystemRoleRename_ReturnsFailureBeforeAuthorityCheck()
    {
        var roleId = Guid.NewGuid();
        var role = PlatformFixtures.Create(AppRoles.Superuser, roleId);
        _roleManager.FindByIdAsync(roleId.ToString()).Returns(role);

        var result = await _sut.UpdateRoleAsync(roleId, new UpdateRoleInput("NewAdmin", null, null), _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.SystemRoleCannotBeRenamed, result.Error);
    }

    [Fact]
    public async Task UpdateRole_NotFound_ReturnsNotFound()
    {
        _roleManager.FindByIdAsync(Arg.Any<string>()).Returns((ApplicationRole?)null);

        var result = await _sut.UpdateRoleAsync(Guid.NewGuid(), new UpdateRoleInput("Name", null, null), _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.RoleNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task UpdateRole_NameTakenByOtherRole_ReturnsFailure()
    {
        SeedCallerAsAdmin();
        var role = SetupCustomRole();
        _roleManager.FindByNameAsync("TakenName")
            .Returns(new ApplicationRole { Id = Guid.NewGuid(), Name = "TakenName" });

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput("TakenName", null, null), _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.RoleNameTaken, result.Error);
    }

    [Theory]
    [InlineData("TakenName")]
    [InlineData(AppRoles.Admin)]
    public async Task UpdateRole_UnauthorizedRenameToInvalidName_ReturnsAuthorityErrorBeforeNameChecks(string newName)
    {
        // The caller holds no roles and the new name is taken or reserved: authority is checked first
        var role = SetupCustomRole();
        _roleManager.FindByNameAsync("TakenName")
            .Returns(new ApplicationRole { Id = Guid.NewGuid(), Name = "TakenName" });

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput(newName, null, null), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
        await _roleManager.DidNotReceive().FindByNameAsync(Arg.Any<string>());
        await _roleManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationRole>());
    }

    [Fact]
    public async Task UpdateRole_DescriptionOfUnheldRoleAboveCallerRank_ReturnsRankInsufficient()
    {
        // A User-rank caller holds every permission the Admin role grants but ranks below it
        SeedCallerAsUser(AppPermissions.PlatformUsers.View);
        var adminRole = PlatformFixtures.Create(AppRoles.Admin);
        _roleManager.FindByIdAsync(adminRole.Id.ToString()).Returns(adminRole);
        SetupClaims(adminRole, AppPermissions.PlatformUsers.View);

        var result = await _sut.UpdateRoleAsync(adminRole.Id,
            new UpdateRoleInput(null, "New description", null), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
        await _roleManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationRole>());
    }

    #endregion

    #region Rank

    /// <summary>Makes the role manager accept a new custom role, as for a free name.</summary>
    private void AcceptNewRole(string name)
    {
        _roleManager.FindByNameAsync(name).Returns((ApplicationRole?)null);
        _roleManager.CreateAsync(Arg.Any<ApplicationRole>()).Returns(IdentityResult.Success);
    }

    /// <summary>Sets up a custom role at the given rank with no permissions.</summary>
    private ApplicationRole SetupRankedCustomRole(int rank)
    {
        var role = PlatformFixtures.Create("Support");
        role.Rank = rank;
        return SetupRole(role);
    }

    [Fact]
    public async Task CreateRole_RankBelowCaller_StoresTheRankAndAuditsIt()
    {
        SeedCallerAsAdmin();
        AcceptNewRole("Support");

        var result = await _sut.CreateRoleAsync(new CreateRoleInput("Support", null, 150), _callerId);

        Assert.True(result.IsSuccess);
        await _roleManager.Received(1).CreateAsync(Arg.Is<ApplicationRole>(r =>
            r.Name == "Support" && r.Rank == 150 && r.Scope == RoleScope.Platform));
        await AssertAuditedByCaller(AuditActions.AdminCreateRole, result.Value, """{"role":"Support","rank":150,"authorityScope":"platform"}""");
    }

    [Fact]
    public async Task CreateRole_RankZero_NeedsNoCallerRank()
    {
        // The caller holds no roles (rank 0): an unranked role carries no hierarchy authority
        AcceptNewRole("Support");

        var result = await _sut.CreateRoleAsync(new CreateRoleInput("Support", null, 0), _callerId);

        Assert.True(result.IsSuccess);
        await _roleManager.Received(1).CreateAsync(Arg.Is<ApplicationRole>(r => r.Rank == 0));
    }

    [Theory]
    [InlineData(200)]
    [InlineData(250)]
    public async Task CreateRole_RankAtOrAboveCaller_ReturnsRankInsufficient(int rank)
    {
        SeedCallerAsAdmin();
        AcceptNewRole("Support");

        var result = await _sut.CreateRoleAsync(new CreateRoleInput("Support", null, rank), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
        Assert.Equal(ErrorType.Validation, result.ErrorType);
        await _roleManager.DidNotReceive().CreateAsync(Arg.Any<ApplicationRole>());
        await AssertNotAudited();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(300)]
    [InlineData(int.MaxValue)]
    public async Task CreateRole_RankOutOfCustomRange_ReturnsRankOutOfRange(int rank)
    {
        // The platform operator outranks every custom role, yet a custom role may never reach
        // the operator's rank
        PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        AcceptNewRole("Support");

        var result = await _sut.CreateRoleAsync(new CreateRoleInput("Support", null, rank), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankOutOfRange, result.Error);
        Assert.Equal(ErrorType.Validation, result.ErrorType);
        await _roleManager.DidNotReceive().CreateAsync(Arg.Any<ApplicationRole>());
    }

    [Fact]
    public async Task CreateRole_CustomCallerRankedAboveTheOperator_StillCannotReachTheOperatorRank()
    {
        // A hand-edited custom platform role above the operator's rank must not let its holder
        // create another one
        var elevated = PlatformFixtures.Create("Elevated");
        elevated.Rank = 400;
        _dbContext.Roles.Add(elevated);
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _callerId, RoleId = elevated.Id });
        await _dbContext.SaveChangesAsync();
        AcceptNewRole("Support");

        var result = await _sut.CreateRoleAsync(new CreateRoleInput("Support", null, 300), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankOutOfRange, result.Error);
    }

    [Fact]
    public async Task CreateRole_JustBelowThePlatformRank_Succeeds()
    {
        PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        AcceptNewRole("Support");

        var result = await _sut.CreateRoleAsync(new CreateRoleInput("Support", null, 299), _callerId);

        Assert.True(result.IsSuccess);
        await _roleManager.Received(1).CreateAsync(Arg.Is<ApplicationRole>(r => r.Rank == 299));
    }

    [Fact]
    public async Task UpdateRole_RankOfCustomRole_SetsItAndAuditsTheChange()
    {
        SeedCallerAsAdmin();
        var role = SetupRankedCustomRole(0);
        _roleManager.UpdateAsync(role).Returns(IdentityResult.Success);

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput(null, null, 150), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal(150, role.Rank);
        await _roleManager.Received(1).UpdateAsync(role);
        await AssertAuditedByCaller(AuditActions.AdminUpdateRole, role.Id,
            """{"role":"Support","rank":150,"previousRank":0,"authorityScope":"platform"}""");
    }

    [Fact]
    public async Task UpdateRole_RenameAndRank_AuditsBothChanges()
    {
        SeedCallerAsAdmin();
        var role = SetupRankedCustomRole(150);
        _roleManager.FindByNameAsync("Helpdesk").Returns((ApplicationRole?)null);
        _roleManager.UpdateAsync(role).Returns(IdentityResult.Success);

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput("Helpdesk", null, 50), _callerId);

        Assert.True(result.IsSuccess);
        await AssertAuditedByCaller(AuditActions.AdminUpdateRole, role.Id,
            """{"role":"Helpdesk","previousName":"Support","rank":50,"previousRank":150,"authorityScope":"platform"}""");
    }

    [Fact]
    public async Task UpdateRole_UnchangedRank_IsNoRankChange()
    {
        SeedCallerAsAdmin();
        var role = SetupRankedCustomRole(150);
        _roleManager.UpdateAsync(role).Returns(IdentityResult.Success);

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput(null, "Support desk", 150), _callerId);

        Assert.True(result.IsSuccess);
        await AssertAuditedByCaller(AuditActions.AdminUpdateRole, role.Id, """{"role":"Support","authorityScope":"platform"}""");
    }

    [Theory]
    [InlineData(200)]
    [InlineData(250)]
    public async Task UpdateRole_NewRankAtOrAboveCaller_ReturnsRankInsufficient(int rank)
    {
        SeedCallerAsAdmin();
        var role = SetupRankedCustomRole(0);

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput(null, null, rank), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
        Assert.Equal(0, role.Rank);
        await _roleManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationRole>());
        await AssertNotAudited();
    }

    [Fact]
    public async Task UpdateRole_LoweringARoleAtCallerRank_ReturnsRankInsufficient()
    {
        // The authority rule reads the role's current rank: an Admin cannot pull down a role
        // ranked at their own level, even to a rank they could otherwise set
        SeedCallerAsAdmin();
        var role = SetupRankedCustomRole(200);

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput(null, null, 50), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
        Assert.Equal(200, role.Rank);
        await _roleManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationRole>());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(300)]
    public async Task UpdateRole_NewRankOutOfCustomRange_ReturnsRankOutOfRange(int rank)
    {
        PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        var role = SetupRankedCustomRole(0);

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput(null, null, rank), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankOutOfRange, result.Error);
        Assert.Equal(0, role.Rank);
        await _roleManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationRole>());
    }

    [Fact]
    public async Task UpdateRole_RankOfHeldRole_IsNotExempt()
    {
        // The caller's own rank comes from the role being re-ranked (User 100 plus Support 150), so
        // the new rank 120 is below it and only the authority rule on the role's current rank
        // refuses: the held-role exemption must not cover a rank change, or a holder could demote
        // every peer holding the role
        SeedCallerAsUser(AppPermissions.PlatformUsers.View);
        var support = PlatformFixtures.SeedAssigned(_dbContext, _callerId, "Support", AppPermissions.PlatformUsers.View);
        support.Rank = 150;
        _dbContext.SaveChanges();
        _roleManager.FindByIdAsync(support.Id.ToString()).Returns(support);
        SetupClaims(support, AppPermissions.PlatformUsers.View);
        _roleManager.UpdateAsync(support).Returns(IdentityResult.Success);

        var result = await _sut.UpdateRoleAsync(support.Id, new UpdateRoleInput(null, null, 120), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
        Assert.Equal(150, support.Rank);
        await _roleManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationRole>());
        await AssertNotAudited();
    }

    /// <summary>Persists a user with the given email verification state, assigned the role.</summary>
    private void AddHolder(Guid roleId, bool emailConfirmed)
    {
        var holderId = AddUser(roleId);
        _dbContext.Users.Single(u => u.Id == holderId).EmailConfirmed = emailConfirmed;
        _dbContext.SaveChanges();
    }

    [Fact]
    public async Task UpdateRole_RaisingRankWithUnverifiedHolder_ReturnsRankRequiresVerifiedHolders()
    {
        // Assignment lets an unverified user hold an unranked role; ranking it afterwards must not
        // hand that user the hierarchy authority assignment would have refused
        SeedCallerAsAdmin();
        var role = SetupRankedCustomRole(0);
        AddHolder(role.Id, emailConfirmed: true);
        AddHolder(role.Id, emailConfirmed: false);

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput(null, null, 150), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankRequiresVerifiedHolders, result.Error);
        Assert.Equal(ErrorType.Validation, result.ErrorType);
        Assert.Equal(0, role.Rank);
        await _roleManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationRole>());
        await AssertNotAudited();
    }

    [Fact]
    public async Task UpdateRole_RaisingRankWithOnlyVerifiedHolders_Succeeds()
    {
        SeedCallerAsAdmin();
        var role = SetupRankedCustomRole(0);
        AddHolder(role.Id, emailConfirmed: true);
        _roleManager.UpdateAsync(role).Returns(IdentityResult.Success);

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput(null, null, 150), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal(150, role.Rank);
    }

    [Theory]
    [InlineData(150, 50)]
    [InlineData(150, 0)]
    public async Task UpdateRole_LoweringRankWithUnverifiedHolder_Succeeds(int currentRank, int newRank)
    {
        // Lowering never grants authority, so it is not held back by an unverified holder
        SeedCallerAsAdmin();
        var role = SetupRankedCustomRole(currentRank);
        AddHolder(role.Id, emailConfirmed: false);
        _roleManager.UpdateAsync(role).Returns(IdentityResult.Success);

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput(null, null, newRank), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal(newRank, role.Rank);
    }

    [Theory]
    [InlineData(150)]
    [InlineData(299)]
    [InlineData(400)]
    public async Task UpdateRole_SystemRoleRankChange_ReturnsFailureBeforeAuthorityCheck(int rank)
    {
        var role = PlatformFixtures.Create(AppRoles.Superuser);
        _roleManager.FindByIdAsync(role.Id.ToString()).Returns(role);

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput(null, null, rank), _callerId);

        Assert.Equal(ErrorMessages.Roles.SystemRoleRankCannotBeChanged, result.Error);
        Assert.Equal(ErrorType.Validation, result.ErrorType);
        await _roleManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationRole>());
    }

    [Fact]
    public async Task UpdateRole_SystemRoleWithItsOwnRank_IsNoRankChange()
    {
        // A client that sends the whole role back with an unchanged rank is not re-ranking it
        PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        var userRole = PlatformFixtures.Create(AppRoles.User);
        _roleManager.FindByIdAsync(userRole.Id.ToString()).Returns(userRole);
        SetupClaims(userRole);
        _roleManager.UpdateAsync(userRole).Returns(IdentityResult.Success);

        var result = await _sut.UpdateRoleAsync(userRole.Id, new UpdateRoleInput(null, "Everyone", 100), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal(100, userRole.Rank);
    }

    [Fact]
    public void BuildUpdateAuditMetadata_RecordsOnlyTheChangedValues()
    {
        Assert.Equal("""{"role":"Ops","authorityScope":"platform"}""",
            RoleManagementService.BuildUpdateAuditMetadata("Ops", null, null));
        Assert.Equal("""{"role":"Ops","previousName":"Old","authorityScope":"platform"}""",
            RoleManagementService.BuildUpdateAuditMetadata("Ops", "Old", null));
        Assert.Equal("""{"role":"Ops","rank":5,"previousRank":0,"authorityScope":"platform"}""",
            RoleManagementService.BuildUpdateAuditMetadata("Ops", null, (5, 0)));
    }

    #endregion

    #region DeleteRole

    [Fact]
    public async Task DeleteRole_SystemRole_ReturnsFailureBeforeAuthorityCheck()
    {
        var roleId = Guid.NewGuid();
        var role = PlatformFixtures.Create(AppRoles.Superuser, roleId);
        _roleManager.FindByIdAsync(roleId.ToString()).Returns(role);

        var result = await _sut.DeleteRoleAsync(roleId, _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.SystemRoleCannotBeDeleted, result.Error);
    }

    [Fact]
    public async Task DeleteRole_NotFound_ReturnsNotFound()
    {
        _roleManager.FindByIdAsync(Arg.Any<string>()).Returns((ApplicationRole?)null);

        var result = await _sut.DeleteRoleAsync(Guid.NewGuid(), _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.RoleNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task DeleteRole_WithUsers_ReturnsFailure()
    {
        SeedCallerAsAdmin();
        var role = SetupCustomRole();

        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { RoleId = role.Id, UserId = Guid.NewGuid() });
        await _dbContext.SaveChangesAsync();

        var result = await _sut.DeleteRoleAsync(role.Id, _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.RoleHasUsers, result.Error);
    }

    [Fact]
    public async Task DeleteRole_CustomNoUsers_SucceedsAndRecordsActor()
    {
        SeedCallerAsUser(AppPermissions.PlatformUsers.View);
        var role = SetupCustomRole(AppPermissions.PlatformUsers.View);
        _roleManager.DeleteAsync(role).Returns(IdentityResult.Success);

        var result = await _sut.DeleteRoleAsync(role.Id, _callerId);

        Assert.True(result.IsSuccess);
        await AssertAuditedByCaller(AuditActions.AdminDeleteRole, role.Id, """{"role":"CustomRole","authorityScope":"platform"}""");
    }

    [Fact]
    public async Task DeleteRole_CustomRoleWithUnheldPermission_ReturnsForbidden()
    {
        SeedCallerAsAdmin(AppPermissions.PlatformRoles.Manage);
        var role = SetupCustomRole(AppPermissions.PlatformUsers.Manage);

        var result = await _sut.DeleteRoleAsync(role.Id, _callerId);

        Assert.Equal(ErrorMessages.Roles.TargetPermissionsUnheld, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await _roleManager.DidNotReceive().DeleteAsync(Arg.Any<ApplicationRole>());
    }

    [Fact]
    public async Task DeleteRole_PlatformOperatorCustomRole_CallerWithoutWildcard_ReturnsForbidden()
    {
        // Rank alone passes (200 > 0). The role grants the wildcard, which also covers permissions
        // added later, so holding every listed permission is not enough.
        SeedCallerAsAdmin(AppPermissions.All.ToArray());
        var role = SetupPlatformOperatorCustomRole();

        var result = await _sut.DeleteRoleAsync(role.Id, _callerId);

        Assert.Equal(ErrorMessages.Roles.TargetPermissionsUnheld, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await _roleManager.DidNotReceive().DeleteAsync(Arg.Any<ApplicationRole>());
        // The wildcard requirement is synthesized; the role's stored claims are never consulted
        await _roleManager.DidNotReceive().GetClaimsAsync(Arg.Any<ApplicationRole>());
    }

    [Fact]
    public async Task DeleteRole_LegacyTenantRole_ReturnsNotFoundEvenForAnOperator()
    {
        PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        var role = SetupLegacyTenantRole(AppPermissions.Users.View);

        var result = await _sut.DeleteRoleAsync(role.Id, _callerId);

        Assert.Equal(ErrorMessages.Roles.RoleNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
        await _roleManager.DidNotReceive().DeleteAsync(Arg.Any<ApplicationRole>());
        await AssertNotAudited();
    }

    [Fact]
    public async Task DeleteRole_RankZeroCaller_ReturnsRankInsufficient()
    {
        PlatformFixtures.SeedAssigned(_dbContext, _callerId, "Ops", AppPermissions.PlatformRoles.Manage);
        var role = SetupCustomRole();

        var result = await _sut.DeleteRoleAsync(role.Id, _callerId);

        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
        await _roleManager.DidNotReceive().DeleteAsync(Arg.Any<ApplicationRole>());
    }

    [Fact]
    public async Task DeleteRole_UnauthorizedCallerOnRoleWithUsers_ReturnsAuthorityErrorBeforeUserCheck()
    {
        // The role still has a holder, but the caller (no roles) fails authority first
        var role = SetupCustomRole();
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { RoleId = role.Id, UserId = Guid.NewGuid() });
        await _dbContext.SaveChangesAsync();

        var result = await _sut.DeleteRoleAsync(role.Id, _callerId);

        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
        await _roleManager.DidNotReceive().DeleteAsync(Arg.Any<ApplicationRole>());
    }

    #endregion

    #region Caller gate

    public static TheoryData<string> Mutations => new()
    {
        "CreateAtRankZero", "DescriptionOfHeldRole", "Delete", "SetPermissions", "SetPosition"
    };

    [Theory]
    [MemberData(nameof(Mutations))]
    public async Task Mutation_AdministrativelyLockedCaller_IsRefusedBeforeAnyChange(string mutation)
    {
        // Every rule would pass: the caller outranks the role, holds everything and could even edit the
        // description of their own role without the authority rule. The live lock refuses them first.
        var adminRole = SeedCallerAsAdmin(AppPermissions.PlatformUsers.View);
        _roleManager.FindByIdAsync(adminRole.Id.ToString()).Returns(adminRole);
        var role = SetupCustomRole();
        _dbContext.Add(new AdministrativeLock { UserId = _callerId, LockId = Guid.NewGuid() });
        _dbContext.SaveChanges();

        var result = mutation switch
        {
            "CreateAtRankZero" => await _sut.CreateRoleAsync(new CreateRoleInput("Auditor", null, 0), _callerId),
            "DescriptionOfHeldRole" => await _sut.UpdateRoleAsync(adminRole.Id,
                new UpdateRoleInput(null, "Documented", null), _callerId),
            "Delete" => await _sut.DeleteRoleAsync(role.Id, _callerId),
            "SetPermissions" => await _sut.SetRolePermissionsAsync(role.Id,
                new SetRolePermissionsInput([AppPermissions.PlatformUsers.View]), _callerId),
            _ => await _sut.SetRolePositionAsync(role.Id, new SetRolePositionInput(null, RolePlacement.NoAuthority),
                _callerId)
        };

        Assert.Equal((ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden), (result.Error, result.ErrorType));
        await _roleManager.DidNotReceive().CreateAsync(Arg.Any<ApplicationRole>());
        await _roleManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationRole>());
        await _roleManager.DidNotReceive().DeleteAsync(Arg.Any<ApplicationRole>());
        Assert.Empty(StoredPermissionsOf(role.Id));
        await AssertNotAudited();
    }

    #endregion

    #region Request aborted after the commit

    [Fact]
    public async Task CreateRole_RequestAbortedAfterCommit_StillPersistsAuditEvent()
    {
        using var request = new CancellationTokenSource();
        _roleManager.CreateAsync(Arg.Any<ApplicationRole>()).Returns(_ => CommitThenAbort(request));

        var result = await CreateServiceWithRealAudit()
            .CreateRoleAsync(new CreateRoleInput("CustomRole", null, 0), _callerId, request.Token);

        Assert.True(result.IsSuccess);
        AssertPersistedAuditEvent(AuditActions.AdminCreateRole, result.Value);
    }

    [Fact]
    public async Task UpdateRole_RequestAbortedAfterCommit_StillPersistsAuditEvent()
    {
        SeedCallerAsAdmin();
        var role = SetupCustomRole();
        using var request = new CancellationTokenSource();
        _roleManager.UpdateAsync(role).Returns(_ => CommitThenAbort(request));

        var result = await CreateServiceWithRealAudit()
            .UpdateRoleAsync(role.Id, new UpdateRoleInput(null, "New description", null), _callerId, request.Token);

        Assert.True(result.IsSuccess);
        AssertPersistedAuditEvent(AuditActions.AdminUpdateRole, role.Id);
    }

    [Fact]
    public async Task DeleteRole_RequestAbortedAfterCommit_StillPersistsAuditEvent()
    {
        SeedCallerAsAdmin();
        var role = SetupCustomRole();
        using var request = new CancellationTokenSource();
        _roleManager.DeleteAsync(role).Returns(_ => CommitThenAbort(request));

        var result = await CreateServiceWithRealAudit().DeleteRoleAsync(role.Id, _callerId, request.Token);

        Assert.True(result.IsSuccess);
        AssertPersistedAuditEvent(AuditActions.AdminDeleteRole, role.Id);
    }

    private static IdentityResult CommitThenAbort(CancellationTokenSource request)
    {
        request.Cancel();
        return IdentityResult.Success;
    }

    /// <summary>Creates the service with the real audit service, which leaves a cancelled event unsaved.</summary>
    private RoleManagementService CreateServiceWithRealAudit() =>
        CreateService(new AuditService(_dbContext, new FakeTimeProvider(), Substitute.For<ILogger<AuditService>>()));

    private void AssertPersistedAuditEvent(string action, Guid roleId)
    {
        var auditEvent = Assert.Single(Read(c => c.AuditEvents.AsNoTracking().ToList()));
        Assert.Equal(action, auditEvent.Action);
        Assert.Equal(_callerId, auditEvent.UserId);
        Assert.Equal(roleId, auditEvent.TargetEntityId);
    }

    #endregion

    #region SetRolePermissions

    [Fact]
    public async Task SetPermissions_ValidPermissions_ReplacesClaimsRotatesHoldersAndRecordsActor()
    {
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage);
        var role = SetupCustomRole(AppPermissions.PlatformUsers.View);
        var holderId = AddUser(role.Id);
        var bystanderId = AddUser();
        string? stampAtEviction = null;
        _hybridCache.When(h => h.RemoveAsync(CacheKeys.SecurityStamp(holderId), Arg.Any<CancellationToken>()))
            .Do(_ => stampAtEviction = ReadUser(holderId).SecurityStamp);

        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput(
                [AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage, AppPermissions.PlatformUsers.View]),
            _callerId);

        Assert.True(result.IsSuccess);
        // The stored set is replaced by the distinct requested set
        Assert.Equal([AppPermissions.PlatformUsers.Manage, AppPermissions.PlatformUsers.View], StoredPermissionsOf(role.Id));
        // Holders get new stamps in the same transaction, so their access tokens with the old
        // permissions stop validating; users without the role are left alone
        AssertRotated(holderId);
        AssertNotRotated(bystanderId);
        await AssertEvicted(holderId);
        await AssertNotEvicted(bystanderId);
        // Evicted only after the rotated stamp was committed, so no request can re-cache the old one
        Assert.Equal(ReadUser(holderId).SecurityStamp, stampAtEviction);
        Assert.False(_dbContext.ChangeTracker.HasChanges());
        // The new permission set is recorded distinct and in ordinal order
        await AssertCommittedAuditByCaller(AuditActions.AdminSetRolePermissions, role.Id,
            """{"role":"CustomRole","permissions":["platform.users.manage","platform.users.view"],"authorityScope":"platform"}""");
        // The application log identifies the role by ID and counts the distinct permissions
        AssertLogged(LogLevel.Information, $"'{role.Id}': 2 permission(s)");
        AssertNotLogged(AppPermissions.PlatformUsers.Manage);
        AssertNotLogged("CustomRole");
    }

    [Fact]
    public async Task SetPermissions_RequestAbortedAfterCommit_StillPersistsAuditEvent()
    {
        // The client disconnects after the commit, while the holders' cache entries are evicted.
        // The real audit service leaves an event whose save was cancelled pending, and nothing saves
        // the context afterwards, so the committed change keeps its audit event only if it is
        // recorded without the request's token
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage);
        var role = SetupCustomRole(AppPermissions.PlatformUsers.View);
        var holderId = AddUser(role.Id);
        using var requestAborted = new CancellationTokenSource();
        _hybridCache.When(h => h.RemoveAsync(CacheKeys.SecurityStamp(holderId), Arg.Any<CancellationToken>()))
            .Do(_ => requestAborted.Cancel());
        var sut = CreateService(new AuditService(_dbContext,
            new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 8, 0, 0, TimeSpan.Zero)),
            Substitute.For<ILogger<AuditService>>()));

        var result = await sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.Manage]), _callerId, requestAborted.Token);

        Assert.True(result.IsSuccess);
        Assert.True(requestAborted.IsCancellationRequested);
        Assert.Equal([AppPermissions.PlatformUsers.Manage], StoredPermissionsOf(role.Id));
        var auditEvent = Assert.Single(Read(c => c.AuditEvents.AsNoTracking().ToList()));
        Assert.Equal(AuditActions.AdminSetRolePermissions, auditEvent.Action);
        Assert.Equal(_callerId, auditEvent.UserId);
        Assert.Equal(AuditTargetTypes.Role, auditEvent.TargetEntityType);
        Assert.Equal(role.Id, auditEvent.TargetEntityId);
        Assert.Equal("""{"role":"CustomRole","permissions":["platform.users.manage"],"authorityScope":"platform"}""", auditEvent.Metadata);
        Assert.False(_dbContext.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task SetPermissions_HolderChangedConcurrently_RetriesFromFreshRowsAndCommits()
    {
        // A holder's row changes between reading the holders and saving (a failed sign-in): the
        // save is rolled back and the holder is read again from its fresh row
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage);
        var role = SetupCustomRole(AppPermissions.PlatformUsers.View);
        var holderId = AddUser(role.Id);
        _concurrentUserWrites.ConflictOnNextSaves(ConcurrentlyFailSignIn);

        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.Manage]), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, _concurrentUserWrites.Conflicts);
        // Exactly the requested set: the claims the failed save carried were saved once
        Assert.Equal([AppPermissions.PlatformUsers.Manage], StoredPermissionsOf(role.Id));
        // The concurrent write is kept and the holder is still rotated
        Assert.Equal(1, ReadUser(holderId).AccessFailedCount);
        AssertRotated(holderId);
        await AssertEvicted(holderId);
        await AssertCommittedAuditByCaller(AuditActions.AdminSetRolePermissions, role.Id,
            """{"role":"CustomRole","permissions":["platform.users.manage"],"authorityScope":"platform"}""");
    }

    [Fact]
    public async Task SetPermissions_OverlappingReplacementsOfEmptyRole_ConflictOnRoleStamp()
    {
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View);
        var role = SetupCustomRole();
        await using var other = TestDbContextFactory.Create(_databaseName, _databaseRoot);
        var competing = await other.Roles.SingleAsync(r => r.Id == role.Id);

        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.View], []), _callerId);
        Assert.True(result.IsSuccess);

        // A writer that read the same role before the commit cannot commit its stale token.
        competing.ConcurrencyStamp = Guid.NewGuid().ToString();
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => other.SaveChangesAsync());
        Assert.Equal([AppPermissions.PlatformUsers.View], StoredPermissionsOf(role.Id));
    }

    [Fact]
    public async Task SetPermissions_TwoEditorsStartingEmpty_RejectsSecondReplacement()
    {
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage);
        var role = SetupCustomRole();
        var first = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.View], []), _callerId);
        Assert.True(first.IsSuccess);

        var holder = AddUser(role.Id);
        var second = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.Manage], []), _callerId);

        Assert.Equal(ErrorMessages.Roles.PermissionsUpdateConflict, second.Error);
        Assert.Equal([AppPermissions.PlatformUsers.View], StoredPermissionsOf(role.Id));
        AssertNotRotated(holder);
        await AssertNotEvicted(holder);
        Assert.False(_dbContext.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task SetPermissions_ExpectedGrantsIgnoreOrderingAndInertClaims()
    {
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage);
        var role = SetupCustomRole(AppPermissions.PlatformUsers.View, "obsolete", AppPermissions.PlatformUsers.Manage);
        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([], [AppPermissions.PlatformUsers.Manage, AppPermissions.PlatformUsers.View]), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Empty(StoredPermissionsOf(role.Id));
    }

    [Fact]
    public async Task SetPermissions_SeveralHoldersChangingConcurrently_CommitsOnce()
    {
        // More holder conflicts than the change has attempts, each on a different holder. The
        // holders' chunk is read and saved again after the first two; the third exhausts its
        // saves and restarts the change from fresh rows, where the fourth is absorbed the same
        // way, and the change still commits once
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage);
        var role = SetupCustomRole(AppPermissions.PlatformUsers.View);
        var holderIds = Enumerable.Range(0, 4).Select(_ => AddUser(role.Id)).ToList();
        _concurrentUserWrites.ConflictOnNextSaves(ConcurrentlyFailSignIn, saves: 4);

        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.Manage]), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal(4, _concurrentUserWrites.Conflicts);
        // Three saves in the first attempt, two in the second
        Assert.Equal(5, _concurrentUserWrites.Saves);
        Assert.Equal([AppPermissions.PlatformUsers.Manage], StoredPermissionsOf(role.Id));
        foreach (var holderId in holderIds)
        {
            // Every holder's concurrent write is kept and every holder is rotated
            Assert.Equal(1, ReadUser(holderId).AccessFailedCount);
            AssertRotated(holderId);
            await AssertEvicted(holderId);
        }

        await AssertCommittedAuditByCaller(AuditActions.AdminSetRolePermissions, role.Id,
            """{"role":"CustomRole","permissions":["platform.users.manage"],"authorityScope":"platform"}""");
    }

    [Fact]
    public async Task SetPermissions_HolderKeepsChangingConcurrently_FailsWithConflictAndChangesNothing()
    {
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage);
        var role = SetupCustomRole(AppPermissions.PlatformUsers.View);
        var holderId = AddUser(role.Id);
        _concurrentUserWrites.ConflictOnNextSaves(ConcurrentlyFailSignIn, saves: int.MaxValue);

        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.Manage]), _callerId);

        // A stable, retryable failure instead of an unhandled exception; the bounded retry stops
        // after three saves of the holder's chunk in each of three attempts
        Assert.Equal(ErrorMessages.Roles.PermissionsUpdateConflict, result.Error);
        Assert.Equal(ErrorType.Validation, result.ErrorType);
        Assert.Equal(9, _concurrentUserWrites.Conflicts);
        // Nothing committed, nothing evicted or audited, and nothing staged is left behind for a
        // later save on the shared context
        Assert.Equal([AppPermissions.PlatformUsers.View], StoredPermissionsOf(role.Id));
        AssertNotRotated(holderId);
        await AssertNotEvicted(holderId);
        Assert.False(_dbContext.ChangeTracker.HasChanges());
        await AssertNotAudited();
    }

    [Fact]
    public void BuildSetPermissionsAuditMetadata_RecordsRoleAndPermissionsInOrdinalOrder()
    {
        // Pins the helper's shape (key names, ordinal order); the set-permissions success tests
        // assert that the success path records it with the caller as actor
        var metadata = RoleManagementService.BuildSetPermissionsAuditMetadata("CustomRole",
            [AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage]);

        Assert.Equal("""{"role":"CustomRole","permissions":["platform.users.manage","platform.users.view"],"authorityScope":"platform"}""", metadata);
    }

    [Fact]
    public void BuildSetPermissionsAuditMetadata_NoPermissions_RecordsEmptySet()
    {
        var metadata = RoleManagementService.BuildSetPermissionsAuditMetadata("CustomRole", []);

        Assert.Equal("""{"role":"CustomRole","permissions":[],"authorityScope":"platform"}""", metadata);
    }

    [Fact]
    public async Task SetPermissions_SuperuserRole_ReturnsFailure()
    {
        var roleId = PlatformFixtures.Seed(_dbContext, AppRoles.Superuser).Id;

        var result = await _sut.SetRolePermissionsAsync(roleId,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.View]),
            _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.PlatformOperatorPermissionsFixed, result.Error);
    }

    [Fact]
    public async Task SetPermissions_LegacyTenantRole_ReturnsNotFoundAndKeepsItsClaims()
    {
        // Even an operator cannot read or rewrite stored legacy data through the platform role API
        PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        var role = SetupLegacyTenantRole(AppPermissions.Users.View);
        var stamp = Read(c => c.Roles.AsNoTracking().Single(r => r.Id == role.Id).ConcurrencyStamp);

        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.View]), _callerId);

        Assert.Equal(ErrorMessages.Roles.RoleNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
        Assert.Equal([AppPermissions.Users.View], StoredPermissionsOf(role.Id));
        Assert.Equal(stamp, Read(c => c.Roles.AsNoTracking().Single(r => r.Id == role.Id).ConcurrencyStamp));
        await AssertNotAudited();
    }

    [Theory]
    [InlineData(AppPermissions.Users.View)]
    [InlineData(AppPermissions.Roles.Manage)]
    [InlineData(AppPermissions.Assistant.Use)]
    public async Task SetPermissions_TenantPermission_ReturnsInvalidPermission(string tenantPermission)
    {
        // A platform role grants only platform permissions, so even an operator cannot store a
        // tenant-scope value on one
        PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        var role = SetupCustomRole();

        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.View, tenantPermission]), _callerId);

        Assert.Equal(ErrorMessages.Roles.InvalidPermission, result.Error);
        Assert.Equal(ErrorType.Validation, result.ErrorType);
        Assert.Empty(StoredPermissionsOf(role.Id));
        await AssertNotAudited();
    }

    [Fact]
    public async Task SetPermissions_UnauthorizedCallerWithTenantPermission_ReturnsAuthorityErrorFirst()
    {
        // Check order: the authority rule runs before validity
        var role = SetupCustomRole();

        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.Users.View]), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
    }

    [Fact]
    public async Task SetPermissions_UnheldTenantPermission_ReturnsInvalidPermissionBeforeEscalationGuard()
    {
        // Check order: validity runs before the escalation guard, so a tenant permission the caller
        // does not hold reports that it cannot be granted at all, not that it is unheld
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View);
        var role = SetupCustomRole();

        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.Roles.Manage]), _callerId);

        Assert.Equal(ErrorMessages.Roles.InvalidPermission, result.Error);
    }

    [Fact]
    public async Task SetPermissions_UnheldPlatformPermission_ReturnsCannotGrantUnheld()
    {
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View);
        var role = SetupCustomRole();

        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.Jobs.View]), _callerId);

        Assert.Equal(ErrorMessages.Roles.CannotGrantUnheldPermission, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
    }

    [Fact]
    public async Task SetPermissions_LegacyRolesManageHolder_IsRefused()
    {
        // roles.manage held through a legacy tenant-scope role at a high rank lends no platform authority,
        // so the caller lacks platform.roles.manage and every mutation is refused by the caller gate
        RevokeRoleManagementGrant();
        var legacyAdmin = PlatformFixtures.LegacyTenantRole(AppRoles.Admin);
        _dbContext.Roles.Add(legacyAdmin);
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _callerId, RoleId = legacyAdmin.Id });
        _dbContext.RoleClaims.AddRange(new[] { AppPermissions.Roles.Manage, AppPermissions.Users.View }
            .Select(permission => new IdentityRoleClaim<Guid>
            {
                RoleId = legacyAdmin.Id,
                ClaimType = AppPermissions.ClaimType,
                ClaimValue = permission
            }));
        _dbContext.SaveChanges();
        var role = SetupCustomRole();

        var result = await _sut.SetRolePermissionsAsync(role.Id, new SetRolePermissionsInput([]), _callerId);
        var detail = (await _sut.GetRoleDetailAsync(role.Id, _callerId)).Value;
        var authority = await _sut.GetCallerAuthorityAsync(_callerId);

        Assert.Equal((ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden), (result.Error, result.ErrorType));
        Assert.False(detail.CanManage);
        Assert.Equal(RoleLockReason.RankEqualsCaller, detail.LockReason);
        Assert.Equal((0, false), (authority.Rank, authority.CanManageRoles));
        Assert.Empty(authority.HighestRoles);
    }

    [Fact]
    public async Task SetPermissions_PlatformPermissionOnPlatformRole_PassesScopeCheck()
    {
        // A platform-scope role that does not grant everything may hold platform permissions
        PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        var platformRole = PlatformFixtures.Create("PlatformSupport");
        platformRole.Scope = RoleScope.Platform;
        var role = SetupRole(platformRole);

        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.Jobs.View]), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal([AppPermissions.Jobs.View], StoredPermissionsOf(role.Id));
    }

    [Fact]
    public async Task SetPermissions_InvalidPermission_ReturnsFailure()
    {
        var roleId = SetupCustomRole().Id;

        SeedCallerAsAdmin();

        var result = await _sut.SetRolePermissionsAsync(roleId,
            new SetRolePermissionsInput(["invalid.permission"]),
            _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.InvalidPermission, result.Error);
    }

    [Fact]
    public async Task SetPermissions_NotFound_ReturnsNotFound()
    {
        var result = await _sut.SetRolePermissionsAsync(Guid.NewGuid(),
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.View]),
            _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.RoleNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task SetPermissions_CallerLacksPermission_ReturnsForbidden()
    {
        var roleId = SetupCustomRole().Id;

        var callerId = Guid.NewGuid();
        PlatformFixtures.SeedAssigned(_dbContext, callerId, AppRoles.Admin, AppPermissions.PlatformRoles.Manage);

        var result = await _sut.SetRolePermissionsAsync(roleId,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.View]),
            callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.CannotGrantUnheldPermission, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
    }

    [Fact]
    public async Task SetPermissions_CallerHoldsSubsetOfRequested_ReturnsForbidden()
    {
        var roleId = SetupCustomRole().Id;

        var callerId = Guid.NewGuid();
        PlatformFixtures.SeedAssigned(_dbContext, callerId, AppRoles.Admin,
            AppPermissions.PlatformRoles.Manage, AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage);

        var result = await _sut.SetRolePermissionsAsync(roleId,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage, AppPermissions.PlatformRoles.View]),
            callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.CannotGrantUnheldPermission, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
    }

    [Fact]
    public async Task SetPermissions_CallerWithoutRoles_ReturnsRankInsufficient()
    {
        var roleId = SetupCustomRole().Id;

        // The caller holds only the rank-0 role management grant: rank 0 is not above the custom role's rank 0.
        var result = await _sut.SetRolePermissionsAsync(roleId,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.View]),
            _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
        Assert.Equal(ErrorType.Validation, result.ErrorType);
    }

    [Fact]
    public async Task SetPermissions_RoleAtCallerRank_ReturnsRankInsufficient()
    {
        var admin = SeedCallerAsAdmin(AppPermissions.PlatformUsers.View);
        var peer = SetupRole(new ApplicationRole
        {
            Id = Guid.NewGuid(),
            Name = "Peer",
            Rank = admin.Rank,
            Scope = RoleScope.Platform
        });

        var result = await _sut.SetRolePermissionsAsync(peer.Id,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.View]), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
    }

    [Fact]
    public async Task SetPermissions_RoleAboveCallerRank_ReturnsRankInsufficientEvenWhenHoldingAll()
    {
        // A User-rank caller holds every permission the Admin role grants and requests only
        // held ones, so the rank comparison alone rejects it
        SeedCallerAsUser(AppPermissions.PlatformUsers.View);
        var adminRole = SetupRole(PlatformFixtures.Create(AppRoles.Admin), AppPermissions.PlatformUsers.View);

        var result = await _sut.SetRolePermissionsAsync(adminRole.Id,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.View]), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
    }

    [Fact]
    public async Task SetPermissions_UnauthorizedCallerWithInvalidPermission_ReturnsAuthorityErrorBeforeValidation()
    {
        // The caller holds no roles and the request is invalid too: authority is checked first
        var role = SetupCustomRole();

        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput(["invalid.permission"]), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
    }

    [Fact]
    public async Task SetPermissions_RoleWithUnheldCurrentPermission_ReturnsForbiddenEvenWhenRemoving()
    {
        // Removing platform.users.manage from a role the caller cannot fully see is still managing it
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View);
        var role = SetupCustomRole(AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage);

        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.View]), _callerId);

        Assert.Equal(ErrorMessages.Roles.TargetPermissionsUnheld, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
    }

    [Fact]
    public async Task SetPermissions_SuperuserCaller_PassesAuthorityForAnyCustomRole()
    {
        PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        var role = SetupCustomRole(AppPermissions.PlatformRoles.Manage, AppPermissions.PlatformUsers.Manage);

        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.View]), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal([AppPermissions.PlatformUsers.View], StoredPermissionsOf(role.Id));
    }

    [Fact]
    public async Task SetPermissions_EmptyPermissions_SkipsEscalationCheck()
    {
        // Caller outranks the role but holds no permissions - an empty list short-circuits the
        // guard, and the role's inert stored value is replaced by the empty set
        SeedCallerAsAdmin();
        var role = SetupCustomRole("legacy.permission");

        var result = await _sut.SetRolePermissionsAsync(role.Id, new SetRolePermissionsInput([]), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Empty(StoredPermissionsOf(role.Id));
    }

    [Fact]
    public async Task SetPermissions_MultipleCallerRoles_AggregatesPermissions()
    {
        var role = SetupCustomRole();

        var callerId = Guid.NewGuid();
        PlatformFixtures.SeedAssigned(_dbContext, callerId, AppRoles.User, AppPermissions.PlatformRoles.Manage);
        PlatformFixtures.SeedAssigned(_dbContext, callerId, "RoleA", AppPermissions.PlatformUsers.View);
        PlatformFixtures.SeedAssigned(_dbContext, callerId, "RoleB", AppPermissions.PlatformUsers.Manage);

        // Caller holds platform.users.view via RoleA and platform.users.manage via RoleB - combined they cover both
        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage]),
            callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal([AppPermissions.PlatformUsers.Manage, AppPermissions.PlatformUsers.View], StoredPermissionsOf(role.Id));
    }

    [Fact]
    public async Task SetPermissions_OrphanRoleAssignment_ContinuesGracefully()
    {
        var role = SetupCustomRole();

        var callerId = Guid.NewGuid();

        // Orphan assignment: the referenced role row does not exist - skipped by the join.
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = callerId, RoleId = Guid.NewGuid() });
        await _dbContext.SaveChangesAsync();

        // RealRole has the required permission
        PlatformFixtures.SeedAssigned(_dbContext, callerId, AppRoles.User, AppPermissions.PlatformRoles.Manage);
        PlatformFixtures.SeedAssigned(_dbContext, callerId, "RealRole", AppPermissions.PlatformUsers.View);

        // Passes the escalation guard despite the orphan assignment
        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.View]),
            callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal([AppPermissions.PlatformUsers.View], StoredPermissionsOf(role.Id));
    }

    [Fact]
    public async Task SetPermissions_PlatformOperatorCaller_SkipsPermissionCheck()
    {
        var role = SetupCustomRole();

        var callerId = Guid.NewGuid();
        PlatformFixtures.SeedAssigned(_dbContext, callerId, AppRoles.Superuser);

        // A platform-operator caller passes the escalation check even without explicit
        // permission claims
        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage]),
            callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal([AppPermissions.PlatformUsers.Manage, AppPermissions.PlatformUsers.View], StoredPermissionsOf(role.Id));
        // The resolver and permission replacement both read claims inside the transaction.
        await _roleManager.DidNotReceive().GetClaimsAsync(Arg.Any<ApplicationRole>());
    }

    #endregion

    #region GetAllPermissions

    [Fact]
    public void GetAllPermissions_ReturnsGroupedPermissions()
    {
        var permissions = _sut.GetAllPermissions();

        Assert.NotEmpty(permissions);
        Assert.Contains(permissions, g => g.Category == "PlatformUsers");
        Assert.Contains(permissions, g => g.Category == "PlatformRoles");
        Assert.Contains(permissions, g => g.Category == "Jobs");
        Assert.Equal(AppPermissions.Platform, permissions.SelectMany(g => g.Permissions));
    }

    [Theory]
    [InlineData("Users")]
    [InlineData("Roles")]
    public void GetAllPermissions_OmitsTenantCategories(string category)
        => Assert.DoesNotContain(_sut.GetAllPermissions(), g => g.Category == category);

    [Theory]
    [InlineData("PlatformUsers", RoleScope.Platform)]
    [InlineData("PlatformRoles", RoleScope.Platform)]
    [InlineData("Jobs", RoleScope.Platform)]
    [InlineData("OAuthProviders", RoleScope.Platform)]
    public void GetAllPermissions_ReportsEachCategoryScope(string category, RoleScope expectedScope)
    {
        var group = Assert.Single(_sut.GetAllPermissions(), g => g.Category == category);

        Assert.Equal(expectedScope, group.Scope);
        Assert.All(group.Permissions, p => Assert.Equal(expectedScope, AppPermissions.GetScope(p)));
    }

    #endregion

    #region GetRoleDetail

    [Fact]
    public async Task GetRoleDetail_Found_ReturnsSuccess()
    {
        var roleId = Guid.NewGuid();
        var role = new ApplicationRole
        {
            Id = roleId,
            Name = "CustomRole",
            Description = "A role",
            Scope = RoleScope.Platform
        };
        _roleManager.FindByIdAsync(roleId.ToString()).Returns(role);

        var result = await _sut.GetRoleDetailAsync(roleId, _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal("CustomRole", result.Value.Name);
        Assert.Equal("A role", result.Value.Description);
        Assert.Equal(0, result.Value.Rank);
        Assert.Equal(RoleScope.Platform, result.Value.Scope);
        Assert.False(result.Value.GrantsAllPermissions);
    }

    [Fact]
    public async Task GetRoleDetail_PlatformOperatorRole_ExposesMetadata()
    {
        var roleId = Guid.NewGuid();
        var role = PlatformFixtures.Create(AppRoles.Superuser, roleId);
        _roleManager.FindByIdAsync(roleId.ToString()).Returns(role);

        var result = await _sut.GetRoleDetailAsync(roleId, _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal(300, result.Value.Rank);
        Assert.Equal(RoleScope.Platform, result.Value.Scope);
        Assert.True(result.Value.GrantsAllPermissions);
        Assert.True(result.Value.IsSystem);
        Assert.False(result.Value.CanManage);
        Assert.False(result.Value.CanEditDescription);
    }

    [Fact]
    public async Task GetRoleDetail_NotFound_ReturnsNotFound()
    {
        _roleManager.FindByIdAsync(Arg.Any<string>()).Returns((ApplicationRole?)null);

        var result = await _sut.GetRoleDetailAsync(Guid.NewGuid(), _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.RoleNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task GetRoleDetail_CustomRoleWithHeldPermissions_CanManage()
    {
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View, AppPermissions.PlatformRoles.Manage);
        var role = SetupCustomRole(AppPermissions.PlatformUsers.View);

        var result = await _sut.GetRoleDetailAsync(role.Id, _callerId);

        Assert.True(result.Value.CanManage);
        Assert.True(result.Value.CanEditDescription);
        Assert.Equal([AppPermissions.PlatformUsers.View], result.Value.Permissions);
    }

    [Fact]
    public async Task GetRoleDetail_CustomRoleWithUnheldPermissions_CannotManage()
    {
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View, AppPermissions.PlatformRoles.Manage);
        var role = SetupCustomRole(AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage);

        var result = await _sut.GetRoleDetailAsync(role.Id, _callerId);

        Assert.False(result.Value.CanManage);
        Assert.False(result.Value.CanEditDescription);
    }

    [Fact]
    public async Task GetRoleDetail_OwnRoleAtTopRank_DescriptionOnly()
    {
        var adminRole = SeedCallerAsAdmin(AppPermissions.PlatformUsers.View, AppPermissions.PlatformRoles.Manage);
        _roleManager.FindByIdAsync(adminRole.Id.ToString()).Returns(adminRole);
        SetupClaims(adminRole, AppPermissions.PlatformUsers.View, AppPermissions.PlatformRoles.Manage);

        var result = await _sut.GetRoleDetailAsync(adminRole.Id, _callerId);

        Assert.False(result.Value.CanManage);
        Assert.True(result.Value.CanEditDescription);
    }

    [Fact]
    public async Task GetRoleDetail_ViewerWithoutRolesManage_CannotChangeAnyRole()
    {
        RevokeRoleManagementGrant();
        // The caller holds platform.roles.view but not platform.roles.manage. The authority rule
        // alone would allow the User role (rank 200 > 100, no permissions) and the description of the
        // held Admin role, but every role mutation endpoint requires platform.roles.manage, so both
        // flags are false.
        string[] adminDefaults = [AppPermissions.PlatformRoles.View, AppPermissions.PlatformUsers.View];
        var adminRole = SeedCallerAsAdmin(adminDefaults);
        _roleManager.FindByIdAsync(adminRole.Id.ToString()).Returns(adminRole);
        SetupClaims(adminRole, adminDefaults);
        var userRole = PlatformFixtures.Create(AppRoles.User);
        _roleManager.FindByIdAsync(userRole.Id.ToString()).Returns(userRole);
        SetupClaims(userRole);

        var userRoleDetail = await _sut.GetRoleDetailAsync(userRole.Id, _callerId);
        var adminRoleDetail = await _sut.GetRoleDetailAsync(adminRole.Id, _callerId);

        Assert.False(userRoleDetail.Value.CanManage);
        Assert.False(userRoleDetail.Value.CanEditDescription);
        Assert.False(adminRoleDetail.Value.CanManage);
        Assert.False(adminRoleDetail.Value.CanEditDescription);
    }

    [Fact]
    public async Task GetRoleDetail_SuperuserViewingOwnRole_DescriptionOnly()
    {
        var superuserRole = PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        _roleManager.FindByIdAsync(superuserRole.Id.ToString()).Returns(superuserRole);

        var result = await _sut.GetRoleDetailAsync(superuserRole.Id, _callerId);

        Assert.False(result.Value.CanManage);
        Assert.True(result.Value.CanEditDescription);
    }

    [Fact]
    public async Task GetRoleDetail_SuperuserViewingAdminRole_CanManage()
    {
        PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        var adminRole = PlatformFixtures.Create(AppRoles.Admin);
        _roleManager.FindByIdAsync(adminRole.Id.ToString()).Returns(adminRole);
        SetupClaims(adminRole, AppPermissions.PlatformUsers.View);

        var result = await _sut.GetRoleDetailAsync(adminRole.Id, _callerId);

        Assert.True(result.Value.CanManage);
        Assert.True(result.Value.CanEditDescription);
    }

    [Fact]
    public async Task GetRoleDetail_PlatformOperatorCustomRole_CallerWithoutWildcard_CannotManage()
    {
        // Rank alone passes (200 > 0) and the role stores no claims. The role grants the wildcard,
        // which also covers permissions added later, so holding every listed permission
        // (platform.roles.manage included) is not enough.
        SeedCallerAsAdmin(AppPermissions.All.ToArray());
        var role = SetupPlatformOperatorCustomRole();

        var result = await _sut.GetRoleDetailAsync(role.Id, _callerId);

        Assert.True(result.Value.GrantsAllPermissions);
        // The wildcard is an authority requirement only; it never appears as a stored permission
        Assert.Empty(result.Value.Permissions);
        Assert.False(result.Value.CanManage);
        Assert.False(result.Value.CanEditDescription);
    }

    [Fact]
    public async Task GetRoleDetail_LegacyTenantRole_ReturnsNotFoundEvenForAnOperator()
    {
        PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        var role = SetupLegacyTenantRole(AppPermissions.Users.View);

        var result = await _sut.GetRoleDetailAsync(role.Id, _callerId);

        Assert.Equal(ErrorMessages.Roles.RoleNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task UpdateRole_LegacyTenantRole_ReturnsNotFoundEvenForAHeldDescriptionEdit()
    {
        // The description exemption for a held role does not reach legacy data either
        var legacy = SetupLegacyTenantRole(AppPermissions.Users.View);
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _callerId, RoleId = legacy.Id });
        PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);

        var result = await _sut.UpdateRoleAsync(legacy.Id, new UpdateRoleInput(null, "Edited", null), _callerId);

        Assert.Equal(ErrorMessages.Roles.RoleNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
        await _roleManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationRole>());
    }

    [Fact]
    public async Task GetRoleDetail_TenantAndUnknownClaimsOnPlatformRole_AreOmittedAndNotRequired()
    {
        // Stored values a platform role cannot grant (a tenant permission, an unknown value) are
        // neither reported nor required of the caller
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View, AppPermissions.PlatformRoles.Manage);
        var role = SetupCustomRole(AppPermissions.PlatformUsers.View, AppPermissions.Users.Manage, "legacy.permission");

        var result = await _sut.GetRoleDetailAsync(role.Id, _callerId);

        Assert.Equal([AppPermissions.PlatformUsers.View], result.Value.Permissions);
        Assert.True(result.Value.CanManage);
    }

    [Fact]
    public async Task EditorRoundTrip_TenantClaimOnPlatformRole_DetailOmitsItAndSavingTheDetailBackRemovesIt()
    {
        // A tenant claim stored on a platform role grants nothing on a platform request. The detail
        // omits it, the expected set read back matches, and saving the returned set passes the
        // authority, validity and escalation checks without the caller holding the tenant
        // permission, then replaces every stored claim of the role, so the tenant one is gone.
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View, AppPermissions.PlatformRoles.Manage);
        var role = SetupCustomRole(AppPermissions.PlatformUsers.View, AppPermissions.Roles.Manage);

        var detail = await _sut.GetRoleDetailAsync(role.Id, _callerId);
        Assert.Equal([AppPermissions.PlatformUsers.View], detail.Value.Permissions);
        Assert.True(detail.Value.CanManage);

        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput(detail.Value.Permissions, ExpectedPermissions: detail.Value.Permissions),
            _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal([AppPermissions.PlatformUsers.View], StoredPermissionsOf(role.Id));
    }

    #endregion

    #region Read model authority

    /// <summary>
    /// Assigns the caller a role with the given name, rank and permissions. Built-in names keep
    /// their definition's rank unless <paramref name="rank"/> is given.
    /// </summary>
    private ApplicationRole SeedCallerRole(string name, int? rank, params string[] permissions)
    {
        var role = PlatformFixtures.SeedAssigned(_dbContext, _callerId, name, permissions);
        if (rank is { } explicitRank)
        {
            role.Rank = explicitRank;
            _dbContext.SaveChanges();
        }

        return role;
    }

    /// <summary>Makes the role manager return a role (persisted or not) with the given claims.</summary>
    private ApplicationRole ExposeRole(ApplicationRole role, params string[] permissions)
    {
        _roleManager.FindByIdAsync(role.Id.ToString()).Returns(role);
        SetupClaims(role, permissions);
        return role;
    }

    private void AssertLogged(LogLevel level, string text)
        => Assert.Contains(_logger.Entries, entry =>
            entry.Level == level && entry.Message.Contains(text, StringComparison.Ordinal));

    /// <summary>Asserts that no log entry carries the text, neither rendered nor as a structured value.</summary>
    private void AssertNotLogged(string text)
        => Assert.DoesNotContain(_logger.Entries, entry =>
            entry.Message.Contains(text, StringComparison.Ordinal)
            || entry.Values.Any(value => value.Value?.ToString()?.Contains(text, StringComparison.Ordinal) is true));

    private void AssertNoWarningLogged()
        => Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Warning);

    [Fact]
    public async Task GetRoleDetail_RoleAboveCaller_IsRankAboveCallerAndRevealsNothing()
    {
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View, AppPermissions.PlatformRoles.Manage);
        var role = SetupRankedCustomRole(250);
        SetupClaims(role, AppPermissions.PlatformUsers.ViewPii);

        var detail = (await _sut.GetRoleDetailAsync(role.Id, _callerId)).Value;

        Assert.False(detail.CanManage);
        Assert.False(detail.CanEditDescription);
        Assert.False(detail.HeldByCaller);
        Assert.Equal(RoleLockReason.RankAboveCaller, detail.LockReason);
        // missingPermissions explains only a permissions lock
        Assert.Empty(detail.MissingPermissions);
        Assert.Null(detail.RankRange);
        Assert.Null(detail.HasUnverifiedHolders);
        Assert.Empty(detail.GrantablePermissions);
    }

    [Fact]
    public async Task GetRoleDetail_HeldRoleAtCallerRank_IsRankEqualsCallerAndDescriptionOnly()
    {
        var adminRole = ExposeRole(SeedCallerAsAdmin(AppPermissions.PlatformRoles.Manage), AppPermissions.PlatformRoles.Manage);

        var detail = (await _sut.GetRoleDetailAsync(adminRole.Id, _callerId)).Value;

        Assert.Equal(RoleLockReason.RankEqualsCaller, detail.LockReason);
        Assert.True(detail.HeldByCaller);
        Assert.False(detail.CanManage);
        Assert.True(detail.CanEditDescription);
        Assert.Null(detail.RankRange);
    }

    [Fact]
    public async Task GetRoleDetail_UnheldRoleAtCallerRank_IsRankEqualsCallerWithoutDescription()
    {
        SeedCallerAsAdmin(AppPermissions.PlatformRoles.Manage);
        var role = SetupRankedCustomRole(200);

        var detail = (await _sut.GetRoleDetailAsync(role.Id, _callerId)).Value;

        Assert.Equal(RoleLockReason.RankEqualsCaller, detail.LockReason);
        Assert.False(detail.HeldByCaller);
        Assert.False(detail.CanEditDescription);
    }

    [Fact]
    public async Task GetRoleDetail_RoleGrantingUnheldPermissions_ListsExactlyTheMissingOnes()
    {
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View, AppPermissions.PlatformRoles.Manage);
        var role = SetupCustomRole(AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage,
            AppPermissions.PlatformUsers.ViewPii, AppPermissions.Jobs.View, AppPermissions.Users.Manage);

        var detail = (await _sut.GetRoleDetailAsync(role.Id, _callerId)).Value;

        Assert.Equal(RoleLockReason.PermissionsNotHeld, detail.LockReason);
        // Listed in catalog order; the tenant permission grants nothing on a platform role, so it
        // is not missing either
        Assert.Equal([AppPermissions.PlatformUsers.ViewPii, AppPermissions.PlatformUsers.Manage, AppPermissions.Jobs.View],
            detail.MissingPermissions);
        Assert.Empty(detail.GrantablePermissions);
    }

    [Fact]
    public async Task GetRoleDetail_Viewer_ViewsEveryRoleWithTheExpectedReason()
    {
        RevokeRoleManagementGrant();
        // The caller holds platform.roles.view but not platform.roles.manage: every role is locked,
        // User only by the missing endpoint permission
        string[] adminDefaults = [AppPermissions.PlatformRoles.View, AppPermissions.PlatformUsers.View];
        var adminRole = ExposeRole(SeedCallerAsAdmin(adminDefaults), adminDefaults);
        var userRole = ExposeRole(PlatformFixtures.Create(AppRoles.User));
        var superuserRole = ExposeRole(PlatformFixtures.Create(AppRoles.Superuser));

        var user = (await _sut.GetRoleDetailAsync(userRole.Id, _callerId)).Value;
        var admin = (await _sut.GetRoleDetailAsync(adminRole.Id, _callerId)).Value;
        var superuser = (await _sut.GetRoleDetailAsync(superuserRole.Id, _callerId)).Value;

        Assert.Equal(RoleLockReason.RolesManageNotHeld, user.LockReason);
        Assert.Equal(RoleLockReason.RankEqualsCaller, admin.LockReason);
        Assert.True(admin.HeldByCaller);
        Assert.False(admin.CanEditDescription);
        Assert.Equal(RoleLockReason.RankAboveCaller, superuser.LockReason);
        Assert.All([user, admin, superuser], detail => Assert.False(detail.CanManage));
    }

    [Fact]
    public async Task GetRoleDetail_OperatorRoleBelowCallerRank_IsPermissionsNotHeldWithAnEmptyList()
    {
        // The role grants the wildcard, which is never listed: an empty list with the reason means
        // the role grants all permissions
        SeedCallerAsAdmin(AppPermissions.All.ToArray());
        var role = SetupPlatformOperatorCustomRole();

        var detail = (await _sut.GetRoleDetailAsync(role.Id, _callerId)).Value;

        Assert.Equal(RoleLockReason.PermissionsNotHeld, detail.LockReason);
        Assert.Empty(detail.MissingPermissions);
    }

    [Fact]
    public async Task GetRoleDetail_ManageableRole_HasNoReasonAndReportsTheRankRangeBelowTheCaller()
    {
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View, AppPermissions.PlatformRoles.Manage);
        var role = SetupCustomRole(AppPermissions.PlatformUsers.View);

        var detail = (await _sut.GetRoleDetailAsync(role.Id, _callerId)).Value;

        Assert.True(detail.CanManage);
        Assert.Null(detail.LockReason);
        Assert.Empty(detail.MissingPermissions);
        Assert.Equal(new RankRangeOutput(0, 199, false), detail.RankRange);
        Assert.False(detail.HasUnverifiedHolders);
    }

    [Fact]
    public async Task GetRoleDetail_SuperuserCaller_RankRangeStopsBelowTheCeiling()
    {
        PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        var role = SetupCustomRole();

        var detail = (await _sut.GetRoleDetailAsync(role.Id, _callerId)).Value;

        Assert.Equal(new RankRangeOutput(0, 299, true), detail.RankRange);
    }

    [Fact]
    public async Task GetRoleDetail_RankOneCaller_RankRangeIsZeroOnly()
    {
        SeedCallerRole("Junior", 1, AppPermissions.PlatformRoles.Manage);
        var role = SetupCustomRole();

        var detail = (await _sut.GetRoleDetailAsync(role.Id, _callerId)).Value;

        Assert.Equal(new RankRangeOutput(0, 0, false), detail.RankRange);
    }

    [Fact]
    public async Task GetRoleDetail_SystemRole_HasNoRankRangeEvenWhenManageable()
    {
        PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        var adminRole = ExposeRole(SystemPlatformRole("Support", 200), AppPermissions.PlatformUsers.View);

        var detail = (await _sut.GetRoleDetailAsync(adminRole.Id, _callerId)).Value;

        Assert.True(detail.CanManage);
        Assert.Null(detail.RankRange);
        Assert.Null(detail.HasUnverifiedHolders);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task GetRoleDetail_ManageableCustomRole_ReportsUnverifiedHolders(bool emailConfirmed,
        bool expected)
    {
        SeedCallerAsAdmin(AppPermissions.PlatformRoles.Manage);
        var role = SetupCustomRole();
        AddHolder(role.Id, emailConfirmed);

        var detail = (await _sut.GetRoleDetailAsync(role.Id, _callerId)).Value;

        Assert.Equal(expected, detail.HasUnverifiedHolders);
    }

    [Fact]
    public async Task GetRoleDetail_GrantablePermissions_AreTheHeldPlatformPermissions()
    {
        // A caller without platform.users.view_pii or platform.users.manage_2fa, whose role also
        // stores a tenant permission that grants nothing on a platform request
        string[] held =
        [
            AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage, AppPermissions.PlatformUsers.AssignRoles,
            AppPermissions.PlatformRoles.View, AppPermissions.PlatformRoles.Manage, AppPermissions.Jobs.View
        ];
        SeedCallerAsAdmin([.. held, AppPermissions.Users.View]);
        var role = SetupCustomRole(AppPermissions.PlatformUsers.View);

        var detail = (await _sut.GetRoleDetailAsync(role.Id, _callerId)).Value;

        Assert.Equal(AppPermissions.Platform.Where(held.Contains), detail.GrantablePermissions);
        Assert.DoesNotContain(AppPermissions.Users.View, detail.GrantablePermissions);
        Assert.DoesNotContain(AppPermissions.PlatformUsers.ViewPii, detail.GrantablePermissions);
        Assert.DoesNotContain(AppPermissions.PlatformUsers.ManageTwoFactor, detail.GrantablePermissions);
    }

    [Fact]
    public async Task GetRoleDetail_SuperuserCaller_CanGrantEveryPlatformPermissionButNeverTheWildcard()
    {
        PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        var role = SetupCustomRole();

        var detail = (await _sut.GetRoleDetailAsync(role.Id, _callerId)).Value;

        Assert.Equal(AppPermissions.Platform, detail.GrantablePermissions);
        Assert.DoesNotContain(AppPermissions.Wildcard, detail.GrantablePermissions);
    }

    [Fact]
    public async Task GetRoleDetail_OperatorRoleBelowAnOperatorCaller_IsLockedWithNothingGrantable()
    {
        // Fail closed: an operator role requires the wildcard, which even an operator caller,
        // resolved by name, never holds
        PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        var role = SetupPlatformOperatorCustomRole();

        var detail = (await _sut.GetRoleDetailAsync(role.Id, _callerId)).Value;

        Assert.False(detail.CanManage);
        Assert.Equal(RoleLockReason.PermissionsNotHeld, detail.LockReason);
        Assert.Empty(detail.MissingPermissions);
        Assert.Empty(detail.GrantablePermissions);
        Assert.Equal(ErrorMessages.Roles.TargetPermissionsUnheld, (await _sut.DeleteRoleAsync(role.Id, _callerId)).Error);
    }

    [Fact]
    public async Task GetRoleDetail_LockedRole_LogsNoWarningWhileARefusedMutationDoes()
    {
        SeedCallerAsAdmin(AppPermissions.PlatformUsers.View, AppPermissions.PlatformRoles.Manage);
        var role = SetupCustomRole(AppPermissions.PlatformUsers.Manage);

        var detail = await _sut.GetRoleDetailAsync(role.Id, _callerId);

        Assert.Equal(RoleLockReason.PermissionsNotHeld, detail.Value.LockReason);
        AssertNoWarningLogged();

        // The same refusal on a mutation is logged, so the assertion above is not vacuous
        await _sut.DeleteRoleAsync(role.Id, _callerId);
        Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task GetCallerAuthority_TiedRoles_ListsEveryHighestRoleByName()
    {
        var ops = SeedCallerRole("Ops", 200);
        var admin = SeedCallerAsAdmin(AppPermissions.PlatformRoles.Manage);
        SeedCallerRole("Helpdesk", 50);

        var authority = await _sut.GetCallerAuthorityAsync(_callerId);

        Assert.Equal(200, authority.Rank);
        Assert.Equal([new RoleReferenceOutput(admin.Id, AppRoles.Admin), new RoleReferenceOutput(ops.Id, "Ops")],
            authority.HighestRoles);
        Assert.True(authority.CanManageRoles);
        Assert.Equal(new RankRangeOutput(0, 199, false), authority.NewRoleRankRange);
        Assert.Equal(300, authority.TenantRankCeiling);
    }

    [Fact]
    public async Task GetCallerAuthority_NoRoles_IsRankZeroWithNoRange()
    {
        RevokeRoleManagementGrant();
        var authority = await _sut.GetCallerAuthorityAsync(_callerId);

        Assert.Equal(0, authority.Rank);
        Assert.Empty(authority.HighestRoles);
        Assert.False(authority.CanManageRoles);
        Assert.Null(authority.NewRoleRankRange);
        Assert.Equal(300, authority.TenantRankCeiling);
    }

    [Fact]
    public async Task GetCallerAuthority_PlatformOperator_ManagesRolesUpToTheCeiling()
    {
        var superuser = PlatformFixtures.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);

        var authority = await _sut.GetCallerAuthorityAsync(_callerId);

        Assert.Equal(300, authority.Rank);
        Assert.Equal([new RoleReferenceOutput(superuser.Id, AppRoles.Superuser)], authority.HighestRoles);
        Assert.True(authority.CanManageRoles);
        Assert.Equal(new RankRangeOutput(0, 299, true), authority.NewRoleRankRange);
    }

    [Fact]
    public async Task GetCallerAuthority_HighestRoles_AreMatchedByIdNeverByName()
    {
        // Unassigned roles at the caller's rank, one sharing the held role's name, never show
        var admin = SeedCallerAsAdmin();
        PlatformFixtures.Seed(_dbContext, AppRoles.Admin);
        PlatformFixtures.Seed(_dbContext, "Twin").Rank = 200;
        await _dbContext.SaveChangesAsync();

        var authority = await _sut.GetCallerAuthorityAsync(_callerId);

        Assert.Equal([new RoleReferenceOutput(admin.Id, AppRoles.Admin)], authority.HighestRoles);
    }

    [Fact]
    public async Task GetCallerAuthority_OnlyPlatformRolesCount()
    {
        RevokeRoleManagementGrant();
        // A legacy tenant-scope role at a higher rank, with roles.manage, adds neither rank nor permission
        var legacyAdmin = PlatformFixtures.LegacyTenantRole(AppRoles.Admin);
        _dbContext.Roles.Add(legacyAdmin);
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _callerId, RoleId = legacyAdmin.Id });
        _dbContext.RoleClaims.Add(new IdentityRoleClaim<Guid>
        {
            RoleId = legacyAdmin.Id,
            ClaimType = AppPermissions.ClaimType,
            ClaimValue = AppPermissions.Roles.Manage
        });
        var platformRole = SeedCallerRole("Coordinator", 50, AppPermissions.PlatformRoles.View);

        var authority = await _sut.GetCallerAuthorityAsync(_callerId);

        Assert.Equal(50, authority.Rank);
        Assert.Equal([new RoleReferenceOutput(platformRole.Id, "Coordinator")], authority.HighestRoles);
        Assert.False(authority.CanManageRoles);
        Assert.Equal(new RankRangeOutput(0, 49, false), authority.NewRoleRankRange);
    }

    #endregion
}

/// <summary>
/// Role fixtures for platform role management. <see cref="AppRoles.Superuser"/> keeps its built-in
/// definition (the platform operator). The legacy built-in names <see cref="AppRoles.Admin"/> and
/// <see cref="AppRoles.User"/> stand for custom platform roles at their old ranks (200 and 100), so
/// the hierarchy these tests describe is a platform one; every other name is a custom platform role.
/// Legacy tenant-scope rows are built explicitly with <see cref="LegacyTenantRole"/>.
/// </summary>
internal static class PlatformFixtures
{
    /// <summary>Creates a platform role named <paramref name="name"/> (see the class remarks).</summary>
    public static ApplicationRole Create(string name, Guid? id = null)
    {
        var role = TestRoles.Create(name, id);
        if (name != AppRoles.Superuser)
        {
            role.IsSystem = false;
            role.Scope = RoleScope.Platform;
            role.GrantsAllPermissions = false;
        }

        return role;
    }

    /// <summary>A stored legacy tenant-scope role, exactly as <see cref="TestRoles.Create"/> builds it.</summary>
    public static ApplicationRole LegacyTenantRole(string name, Guid? id = null) => TestRoles.Create(name, id);

    /// <summary>Creates and persists a platform role.</summary>
    public static ApplicationRole Seed(MyProjectDbContext dbContext, string name, Guid? id = null)
    {
        var role = Create(name, id);
        dbContext.Roles.Add(role);
        dbContext.SaveChanges();
        return role;
    }

    /// <summary>Creates and persists a platform role assigned to the user, with the given permission claims.</summary>
    public static ApplicationRole SeedAssigned(MyProjectDbContext dbContext, Guid userId, string name,
        params string[] permissions)
    {
        var role = Create(name);
        dbContext.Roles.Add(role);
        dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = userId, RoleId = role.Id });
        dbContext.RoleClaims.AddRange(permissions.Select(permission => new IdentityRoleClaim<Guid>
        {
            RoleId = role.Id,
            ClaimType = AppPermissions.ClaimType,
            ClaimValue = permission
        }));
        dbContext.SaveChanges();
        return role;
    }
}
