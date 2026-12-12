using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Caching.Hybrid;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Application.Identity.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Admin.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Tenancy;

namespace MyProject.Component.Tests.Services;

public class RoleManagementServiceTests : IDisposable
{
    private readonly RoleManager<ApplicationRole> _roleManager;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly HybridCache _hybridCache;
    private readonly IAuditService _auditService;
    private readonly MyProjectDbContext _dbContext;
    private readonly RoleManagementService _sut;

    public RoleManagementServiceTests()
    {
        _roleManager = IdentityMockHelpers.CreateMockRoleManager();
        _userManager = IdentityMockHelpers.CreateMockUserManager();
        _hybridCache = Substitute.For<HybridCache>();
        _dbContext = TestDbContextFactory.Create();
        _auditService = Substitute.For<IAuditService>();
        var logger = Substitute.For<ILogger<RoleManagementService>>();

        _sut = new RoleManagementService(
            _roleManager, _userManager, _dbContext, _hybridCache, _auditService,
            new PermissionEscalationGuard(new RoleAuthorityResolver(_dbContext), new TenantContext()),
            new RoleAuthorityResolver(_dbContext), new TenantContext(), logger);
    }

    private readonly Guid _callerId = Guid.NewGuid();

    /// <summary>Assigns the Admin system role (rank 2) to the caller with the given permissions.</summary>
    private ApplicationRole SeedCallerAsAdmin(params string[] permissions)
        => TestRoles.SeedAssigned(_dbContext, _callerId, AppRoles.Admin, permissions);

    /// <summary>Assigns the User system role (rank 1) to the caller with the given permissions.</summary>
    private ApplicationRole SeedCallerAsUser(params string[] permissions)
        => TestRoles.SeedAssigned(_dbContext, _callerId, AppRoles.User, permissions);

    /// <summary>Creates a rank-0 custom role that the role manager returns with the given permission claims.</summary>
    private ApplicationRole SetupCustomRole(params string[] permissions)
    {
        var role = TestRoles.Create("CustomRole");
        _roleManager.FindByIdAsync(role.Id.ToString()).Returns(role);
        SetupClaims(role, permissions);
        return role;
    }

    /// <summary>
    /// Creates a rank-0 custom role flagged <c>GrantsAllPermissions</c> with no stored permission
    /// claims, which the role manager returns but which is not assigned to the caller. The API
    /// cannot create this shape (<c>GrantsAllPermissions</c> is seed-only), but it ranks below
    /// every system role, so only the wildcard it grants protects it.
    /// </summary>
    private ApplicationRole SetupGrantsAllCustomRole()
    {
        var role = TestRoles.Create("Root");
        role.GrantsAllPermissions = true;
        _roleManager.FindByIdAsync(role.Id.ToString()).Returns(role);
        SetupClaims(role);
        return role;
    }

    private void SetupClaims(ApplicationRole role, params string[] permissions)
    {
        _roleManager.GetClaimsAsync(role).Returns(
            permissions.Select(p => new Claim(AppPermissions.ClaimType, p)).ToList());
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
        _userManager.Dispose();
    }

    #region CreateRole

    [Fact]
    public async Task CreateRole_ValidInput_ReturnsSuccessAndRecordsActor()
    {
        var input = new CreateRoleInput("CustomRole", "A custom role");
        _roleManager.FindByNameAsync("CustomRole").Returns((ApplicationRole?)null);
        _roleManager.CreateAsync(Arg.Any<ApplicationRole>())
            .Returns(IdentityResult.Success);

        var result = await _sut.CreateRoleAsync(input, _callerId);

        Assert.True(result.IsSuccess);
        await AssertAuditedByCaller(AuditActions.AdminCreateRole, result.Value, """{"role":"CustomRole"}""");
    }

    [Fact]
    public async Task CreateRole_DuplicateName_ReturnsFailure()
    {
        var input = new CreateRoleInput("ExistingRole", null);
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
        var input = new CreateRoleInput(systemName, null);

        var result = await _sut.CreateRoleAsync(input, _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.SystemRoleNameReserved, result.Error);
    }

    #endregion

    #region UpdateRole

    [Fact]
    public async Task UpdateRole_CustomRoleByHigherRankHoldingAll_SucceedsAndRecordsActor()
    {
        SeedCallerAsAdmin(AppPermissions.Users.View);
        var role = SetupCustomRole(AppPermissions.Users.View);
        _roleManager.FindByNameAsync("NewName").Returns((ApplicationRole?)null);
        _roleManager.UpdateAsync(role).Returns(IdentityResult.Success);

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput("NewName", null), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal("NewName", role.Name);
        await AssertAuditedByCaller(AuditActions.AdminUpdateRole, role.Id,
            """{"role":"NewName","previousName":"CustomRole"}""");
    }

    [Fact]
    public async Task UpdateRole_CustomRoleWithUnheldPermission_ReturnsForbidden()
    {
        // Rank alone passes (2 > 0); the role grants roles.manage, which the caller lacks
        SeedCallerAsAdmin(AppPermissions.Users.View);
        var role = SetupCustomRole(AppPermissions.Users.View, AppPermissions.Roles.Manage);

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput("NewName", null), _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.TargetPermissionsUnheld, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await _roleManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationRole>());
    }

    [Fact]
    public async Task UpdateRole_CallerWithoutRoles_ReturnsRankInsufficient()
    {
        var role = SetupCustomRole();

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput("NewName", null), _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
        Assert.Equal(ErrorType.Validation, result.ErrorType);
        await _roleManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationRole>());
    }

    [Fact]
    public async Task UpdateRole_DescriptionOfOwnRoleAtTopRank_IsExempt()
    {
        // Admin cannot manage Admin (equal rank), but may document a role they hold
        var adminRole = SeedCallerAsAdmin(AppPermissions.Users.View);
        _roleManager.FindByIdAsync(adminRole.Id.ToString()).Returns(adminRole);
        _roleManager.UpdateAsync(adminRole).Returns(IdentityResult.Success);

        var result = await _sut.UpdateRoleAsync(adminRole.Id,
            new UpdateRoleInput(AppRoles.Admin, "New description"), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal("New description", adminRole.Description);
        // An API client may resend the unchanged name (the frontend editor sends null when the
        // name is read-only); an unchanged name is not a rename, so no previousName is recorded
        await AssertAuditedByCaller(AuditActions.AdminUpdateRole, adminRole.Id, """{"role":"Admin"}""");
    }

    [Fact]
    public async Task UpdateRole_SuperuserEditsSuperuserDescription_IsExempt()
    {
        var superuserRole = TestRoles.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        _roleManager.FindByIdAsync(superuserRole.Id.ToString()).Returns(superuserRole);
        _roleManager.UpdateAsync(superuserRole).Returns(IdentityResult.Success);

        var result = await _sut.UpdateRoleAsync(superuserRole.Id,
            new UpdateRoleInput(null, "Platform operators"), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal("Platform operators", superuserRole.Description);
        await AssertAuditedByCaller(AuditActions.AdminUpdateRole, superuserRole.Id, """{"role":"Superuser"}""");
    }

    [Fact]
    public async Task UpdateRole_DescriptionOfUnheldRoleAtCallerRank_ReturnsRankInsufficient()
    {
        // The exemption is for held roles only
        SeedCallerAsAdmin();
        var otherAdminRole = TestRoles.Create(AppRoles.Admin);
        _roleManager.FindByIdAsync(otherAdminRole.Id.ToString()).Returns(otherAdminRole);

        var result = await _sut.UpdateRoleAsync(otherAdminRole.Id,
            new UpdateRoleInput(null, "New description"), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
        await _roleManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationRole>());
    }

    [Fact]
    public async Task UpdateRole_RenameOfHeldRole_IsNotExempt()
    {
        // A rank-0 caller holding the custom role may edit its description but not rename it
        var customRole = TestRoles.SeedAssigned(_dbContext, _callerId, "Ops", AppPermissions.Users.View);
        _roleManager.FindByIdAsync(customRole.Id.ToString()).Returns(customRole);
        _roleManager.UpdateAsync(customRole).Returns(IdentityResult.Success);

        var rename = await _sut.UpdateRoleAsync(customRole.Id, new UpdateRoleInput("Renamed", null), _callerId);
        var describe = await _sut.UpdateRoleAsync(customRole.Id, new UpdateRoleInput(null, "Ops team"), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankInsufficient, rename.Error);
        Assert.True(describe.IsSuccess);
    }

    [Fact]
    public async Task UpdateRole_SuperuserEditsAdminRole_Succeeds()
    {
        TestRoles.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        var adminRole = TestRoles.Create(AppRoles.Admin);
        _roleManager.FindByIdAsync(adminRole.Id.ToString()).Returns(adminRole);
        SetupClaims(adminRole, AppPermissions.Users.View, AppPermissions.Roles.Manage);
        _roleManager.UpdateAsync(adminRole).Returns(IdentityResult.Success);

        var result = await _sut.UpdateRoleAsync(adminRole.Id, new UpdateRoleInput(null, "Admins"), _callerId);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task UpdateRole_SystemRoleRename_ReturnsFailureBeforeAuthorityCheck()
    {
        var roleId = Guid.NewGuid();
        var role = TestRoles.Create(AppRoles.Admin, roleId);
        _roleManager.FindByIdAsync(roleId.ToString()).Returns(role);

        var result = await _sut.UpdateRoleAsync(roleId, new UpdateRoleInput("NewAdmin", null), _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.SystemRoleCannotBeRenamed, result.Error);
    }

    [Fact]
    public async Task UpdateRole_NotFound_ReturnsNotFound()
    {
        _roleManager.FindByIdAsync(Arg.Any<string>()).Returns((ApplicationRole?)null);

        var result = await _sut.UpdateRoleAsync(Guid.NewGuid(), new UpdateRoleInput("Name", null), _callerId);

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

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput("TakenName", null), _callerId);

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

        var result = await _sut.UpdateRoleAsync(role.Id, new UpdateRoleInput(newName, null), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
        await _roleManager.DidNotReceive().FindByNameAsync(Arg.Any<string>());
        await _roleManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationRole>());
    }

    [Fact]
    public async Task UpdateRole_DescriptionOfUnheldRoleAboveCallerRank_ReturnsRankInsufficient()
    {
        // A User-rank caller holds every permission the Admin role grants but ranks below it
        SeedCallerAsUser(AppPermissions.Users.View);
        var adminRole = TestRoles.Create(AppRoles.Admin);
        _roleManager.FindByIdAsync(adminRole.Id.ToString()).Returns(adminRole);
        SetupClaims(adminRole, AppPermissions.Users.View);

        var result = await _sut.UpdateRoleAsync(adminRole.Id,
            new UpdateRoleInput(null, "New description"), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
        await _roleManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationRole>());
    }

    #endregion

    #region DeleteRole

    [Fact]
    public async Task DeleteRole_SystemRole_ReturnsFailureBeforeAuthorityCheck()
    {
        var roleId = Guid.NewGuid();
        var role = TestRoles.Create(AppRoles.Admin, roleId);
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
        SeedCallerAsUser(AppPermissions.Users.View);
        var role = SetupCustomRole(AppPermissions.Users.View);
        _roleManager.DeleteAsync(role).Returns(IdentityResult.Success);

        var result = await _sut.DeleteRoleAsync(role.Id, _callerId);

        Assert.True(result.IsSuccess);
        await AssertAuditedByCaller(AuditActions.AdminDeleteRole, role.Id, """{"role":"CustomRole"}""");
    }

    [Fact]
    public async Task DeleteRole_CustomRoleWithUnheldPermission_ReturnsForbidden()
    {
        SeedCallerAsAdmin(AppPermissions.Roles.Manage);
        var role = SetupCustomRole(AppPermissions.Users.Manage);

        var result = await _sut.DeleteRoleAsync(role.Id, _callerId);

        Assert.Equal(ErrorMessages.Roles.TargetPermissionsUnheld, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await _roleManager.DidNotReceive().DeleteAsync(Arg.Any<ApplicationRole>());
    }

    [Fact]
    public async Task DeleteRole_GrantsAllCustomRole_CallerWithoutWildcard_ReturnsForbidden()
    {
        // Rank alone passes (2 > 0). The role grants the wildcard, which also covers permissions
        // added later, so holding every listed permission is not enough.
        SeedCallerAsAdmin(AppPermissions.All.ToArray());
        var role = SetupGrantsAllCustomRole();

        var result = await _sut.DeleteRoleAsync(role.Id, _callerId);

        Assert.Equal(ErrorMessages.Roles.TargetPermissionsUnheld, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await _roleManager.DidNotReceive().DeleteAsync(Arg.Any<ApplicationRole>());
        // The wildcard requirement is synthesized; the role's stored claims are never consulted
        await _roleManager.DidNotReceive().GetClaimsAsync(Arg.Any<ApplicationRole>());
    }

    [Fact]
    public async Task DeleteRole_RankZeroCaller_ReturnsRankInsufficient()
    {
        TestRoles.SeedAssigned(_dbContext, _callerId, "Ops", AppPermissions.Roles.Manage);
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

    #region SetRolePermissions

    [Fact(Skip = "InMemory EF provider does not support ExecuteDeleteAsync - requires Testcontainers (issue #174)")]
    public async Task SetPermissions_ValidPermissions_ReturnsSuccess()
    {
        var roleId = Guid.NewGuid();
        var role = new ApplicationRole { Id = roleId, Name = "CustomRole" };
        _roleManager.FindByIdAsync(roleId.ToString()).Returns(role);

        var callerId = Guid.NewGuid();
        TestRoles.SeedAssigned(_dbContext, callerId, AppRoles.Admin,
            AppPermissions.Users.View, AppPermissions.Users.Manage);

        var result = await _sut.SetRolePermissionsAsync(roleId,
            new SetRolePermissionsInput(
                [AppPermissions.Users.View, AppPermissions.Users.Manage, AppPermissions.Users.View]),
            callerId);

        Assert.True(result.IsSuccess);
        // The new permission set is recorded distinct and in ordinal order
        await _auditService.Received(1).LogAsync(
            AuditActions.AdminSetRolePermissions,
            userId: callerId,
            targetEntityType: AuditTargetTypes.Role,
            targetEntityId: roleId,
            metadata: """{"role":"CustomRole","permissions":["users.manage","users.view"]}""",
            ct: Arg.Any<CancellationToken>());
    }

    [Fact]
    public void BuildSetPermissionsAuditMetadata_RecordsRoleAndPermissionsInOrdinalOrder()
    {
        // Pins the helper's shape (key names, ordinal order). That the success path records this
        // metadata with the caller as actor is asserted only by the skipped test above, until
        // Testcontainers land (issue #174)
        var metadata = RoleManagementService.BuildSetPermissionsAuditMetadata("CustomRole",
            [AppPermissions.Users.View, AppPermissions.Users.Manage]);

        Assert.Equal("""{"role":"CustomRole","permissions":["users.manage","users.view"]}""", metadata);
    }

    [Fact]
    public void BuildSetPermissionsAuditMetadata_NoPermissions_RecordsEmptySet()
    {
        var metadata = RoleManagementService.BuildSetPermissionsAuditMetadata("CustomRole", []);

        Assert.Equal("""{"role":"CustomRole","permissions":[]}""", metadata);
    }

    [Fact]
    public async Task SetPermissions_SuperuserRole_ReturnsFailure()
    {
        var roleId = Guid.NewGuid();
        var role = TestRoles.Create(AppRoles.Superuser, roleId);
        _roleManager.FindByIdAsync(roleId.ToString()).Returns(role);

        var result = await _sut.SetRolePermissionsAsync(roleId,
            new SetRolePermissionsInput([AppPermissions.Users.View]),
            Guid.NewGuid());

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.PlatformOperatorPermissionsFixed, result.Error);
    }

    [Fact]
    public async Task SetPermissions_InvalidPermission_ReturnsFailure()
    {
        var roleId = Guid.NewGuid();
        var role = new ApplicationRole { Id = roleId, Name = "CustomRole" };
        _roleManager.FindByIdAsync(roleId.ToString()).Returns(role);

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
        _roleManager.FindByIdAsync(Arg.Any<string>()).Returns((ApplicationRole?)null);

        var result = await _sut.SetRolePermissionsAsync(Guid.NewGuid(),
            new SetRolePermissionsInput([AppPermissions.Users.View]),
            Guid.NewGuid());

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.RoleNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task SetPermissions_CallerLacksPermission_ReturnsForbidden()
    {
        var roleId = Guid.NewGuid();
        var role = new ApplicationRole { Id = roleId, Name = "CustomRole" };
        _roleManager.FindByIdAsync(roleId.ToString()).Returns(role);

        var callerId = Guid.NewGuid();
        TestRoles.SeedAssigned(_dbContext, callerId, AppRoles.Admin, AppPermissions.Roles.Manage);

        var result = await _sut.SetRolePermissionsAsync(roleId,
            new SetRolePermissionsInput([AppPermissions.Users.View]),
            callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.CannotGrantUnheldPermission, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
    }

    [Fact]
    public async Task SetPermissions_CallerHoldsSubsetOfRequested_ReturnsForbidden()
    {
        var roleId = Guid.NewGuid();
        var role = new ApplicationRole { Id = roleId, Name = "CustomRole" };
        _roleManager.FindByIdAsync(roleId.ToString()).Returns(role);

        var callerId = Guid.NewGuid();
        TestRoles.SeedAssigned(_dbContext, callerId, AppRoles.Admin,
            AppPermissions.Users.View, AppPermissions.Users.Manage);

        var result = await _sut.SetRolePermissionsAsync(roleId,
            new SetRolePermissionsInput([AppPermissions.Users.View, AppPermissions.Users.Manage, AppPermissions.Roles.View]),
            callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.CannotGrantUnheldPermission, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
    }

    [Fact]
    public async Task SetPermissions_CallerWithoutRoles_ReturnsRankInsufficient()
    {
        var roleId = Guid.NewGuid();
        var role = new ApplicationRole { Id = roleId, Name = "CustomRole" };
        _roleManager.FindByIdAsync(roleId.ToString()).Returns(role);

        // Caller has no role assignments in the database: rank 0 is not above the custom role's rank 0.
        var callerId = Guid.NewGuid();

        var result = await _sut.SetRolePermissionsAsync(roleId,
            new SetRolePermissionsInput([AppPermissions.Users.View]),
            callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
        Assert.Equal(ErrorType.Validation, result.ErrorType);
    }

    [Fact]
    public async Task SetPermissions_RoleAtCallerRank_ReturnsRankInsufficient()
    {
        SeedCallerAsAdmin(AppPermissions.Users.View);
        var otherAdminRole = TestRoles.Create(AppRoles.Admin);
        _roleManager.FindByIdAsync(otherAdminRole.Id.ToString()).Returns(otherAdminRole);

        var result = await _sut.SetRolePermissionsAsync(otherAdminRole.Id,
            new SetRolePermissionsInput([AppPermissions.Users.View]), _callerId);

        Assert.Equal(ErrorMessages.Roles.RankInsufficient, result.Error);
    }

    [Fact]
    public async Task SetPermissions_RoleAboveCallerRank_ReturnsRankInsufficientEvenWhenHoldingAll()
    {
        // A User-rank caller holds every permission the Admin role grants and requests only
        // held ones, so the rank comparison alone rejects it
        SeedCallerAsUser(AppPermissions.Users.View);
        var adminRole = TestRoles.Create(AppRoles.Admin);
        _roleManager.FindByIdAsync(adminRole.Id.ToString()).Returns(adminRole);
        SetupClaims(adminRole, AppPermissions.Users.View);

        var result = await _sut.SetRolePermissionsAsync(adminRole.Id,
            new SetRolePermissionsInput([AppPermissions.Users.View]), _callerId);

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
        // Removing roles.manage from a role the caller cannot fully see is still managing it
        SeedCallerAsAdmin(AppPermissions.Users.View);
        var role = SetupCustomRole(AppPermissions.Users.View, AppPermissions.Roles.Manage);

        var result = await _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.Users.View]), _callerId);

        Assert.Equal(ErrorMessages.Roles.TargetPermissionsUnheld, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
    }

    [Fact]
    public async Task SetPermissions_SuperuserCaller_PassesAuthorityForAnyCustomRole()
    {
        TestRoles.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        var role = SetupCustomRole(AppPermissions.Roles.Manage, AppPermissions.Users.Manage);

        // Fails only at ExecuteDeleteAsync (InMemory limitation), after every check passed
        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.Users.View]), _callerId));
    }

    [Fact]
    public async Task SetPermissions_EmptyPermissions_SkipsEscalationCheck()
    {
        var roleId = Guid.NewGuid();
        var role = new ApplicationRole { Id = roleId, Name = "CustomRole" };
        _roleManager.FindByIdAsync(roleId.ToString()).Returns(role);

        // Caller outranks the role but holds no permissions - an empty list short-circuits the guard.
        // The method will fail at ExecuteDeleteAsync (InMemory limitation), confirming the
        // escalation guard passed without requiring any caller permissions.
        SeedCallerAsAdmin();
        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.SetRolePermissionsAsync(roleId,
            new SetRolePermissionsInput([]),
            _callerId));
    }

    [Fact]
    public async Task SetPermissions_MultipleCallerRoles_AggregatesPermissions()
    {
        var roleId = Guid.NewGuid();
        var role = new ApplicationRole { Id = roleId, Name = "CustomRole" };
        _roleManager.FindByIdAsync(roleId.ToString()).Returns(role);

        var callerId = Guid.NewGuid();
        TestRoles.SeedAssigned(_dbContext, callerId, AppRoles.User);
        TestRoles.SeedAssigned(_dbContext, callerId, "RoleA", AppPermissions.Users.View);
        TestRoles.SeedAssigned(_dbContext, callerId, "RoleB", AppPermissions.Users.Manage);

        // Caller holds users.view via RoleA and users.manage via RoleB - combined they cover both.
        // The method will fail at ExecuteDeleteAsync (InMemory limitation), confirming the guard passed.
        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.SetRolePermissionsAsync(roleId,
            new SetRolePermissionsInput([AppPermissions.Users.View, AppPermissions.Users.Manage]),
            callerId));
    }

    [Fact]
    public async Task SetPermissions_OrphanRoleAssignment_ContinuesGracefully()
    {
        var roleId = Guid.NewGuid();
        var role = new ApplicationRole { Id = roleId, Name = "CustomRole" };
        _roleManager.FindByIdAsync(roleId.ToString()).Returns(role);

        var callerId = Guid.NewGuid();

        // Orphan assignment: the referenced role row does not exist - skipped by the join.
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = callerId, RoleId = Guid.NewGuid() });
        await _dbContext.SaveChangesAsync();

        // RealRole has the required permission
        TestRoles.SeedAssigned(_dbContext, callerId, AppRoles.User);
        TestRoles.SeedAssigned(_dbContext, callerId, "RealRole", AppPermissions.Users.View);

        // Should pass the escalation guard despite the orphan assignment
        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.SetRolePermissionsAsync(roleId,
            new SetRolePermissionsInput([AppPermissions.Users.View]),
            callerId));
    }

    [Fact]
    public async Task SetPermissions_GrantsAllCaller_SkipsPermissionCheck()
    {
        var roleId = Guid.NewGuid();
        var role = new ApplicationRole { Id = roleId, Name = "CustomRole" };
        _roleManager.FindByIdAsync(roleId.ToString()).Returns(role);

        var callerId = Guid.NewGuid();
        TestRoles.SeedAssigned(_dbContext, callerId, AppRoles.Superuser);

        // A grants-all caller passes the escalation check even without explicit permission
        // claims. The method will fail at ExecuteDeleteAsync (InMemory provider limitation),
        // confirming the escalation guard passed.
        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.SetRolePermissionsAsync(roleId,
            new SetRolePermissionsInput([AppPermissions.Users.View, AppPermissions.Users.Manage]),
            callerId));

        // Caller permissions come from the database via the resolver; RoleManager claims are
        // read only for the target role's current permissions
        await _roleManager.DidNotReceive().GetClaimsAsync(Arg.Is<ApplicationRole>(r => r.Id != roleId));
    }

    #endregion

    #region GetAllPermissions

    [Fact]
    public void GetAllPermissions_ReturnsGroupedPermissions()
    {
        var permissions = _sut.GetAllPermissions();

        Assert.NotEmpty(permissions);
        Assert.Contains(permissions, g => g.Category == "Users");
        Assert.Contains(permissions, g => g.Category == "Roles");
        Assert.Contains(permissions, g => g.Category == "Jobs");
    }

    #endregion

    #region GetRoleDetail

    [Fact]
    public async Task GetRoleDetail_Found_ReturnsSuccess()
    {
        var roleId = Guid.NewGuid();
        var role = new ApplicationRole { Id = roleId, Name = "CustomRole", Description = "A role" };
        _roleManager.FindByIdAsync(roleId.ToString()).Returns(role);

        var result = await _sut.GetRoleDetailAsync(roleId, _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal("CustomRole", result.Value.Name);
        Assert.Equal("A role", result.Value.Description);
        Assert.Equal(0, result.Value.Rank);
        Assert.False(result.Value.GrantsAllPermissions);
    }

    [Fact]
    public async Task GetRoleDetail_GrantsAllRole_ExposesMetadata()
    {
        var roleId = Guid.NewGuid();
        var role = TestRoles.Create(AppRoles.Superuser, roleId);
        _roleManager.FindByIdAsync(roleId.ToString()).Returns(role);

        var result = await _sut.GetRoleDetailAsync(roleId, _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal(3, result.Value.Rank);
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
        SeedCallerAsAdmin(AppPermissions.Users.View, AppPermissions.Roles.Manage);
        var role = SetupCustomRole(AppPermissions.Users.View);

        var result = await _sut.GetRoleDetailAsync(role.Id, _callerId);

        Assert.True(result.Value.CanManage);
        Assert.True(result.Value.CanEditDescription);
        Assert.Equal([AppPermissions.Users.View], result.Value.Permissions);
    }

    [Fact]
    public async Task GetRoleDetail_CustomRoleWithUnheldPermissions_CannotManage()
    {
        SeedCallerAsAdmin(AppPermissions.Users.View, AppPermissions.Roles.Manage);
        var role = SetupCustomRole(AppPermissions.Users.View, AppPermissions.Users.Manage);

        var result = await _sut.GetRoleDetailAsync(role.Id, _callerId);

        Assert.False(result.Value.CanManage);
        Assert.False(result.Value.CanEditDescription);
    }

    [Fact]
    public async Task GetRoleDetail_OwnRoleAtTopRank_DescriptionOnly()
    {
        var adminRole = SeedCallerAsAdmin(AppPermissions.Users.View, AppPermissions.Roles.Manage);
        _roleManager.FindByIdAsync(adminRole.Id.ToString()).Returns(adminRole);
        SetupClaims(adminRole, AppPermissions.Users.View, AppPermissions.Roles.Manage);

        var result = await _sut.GetRoleDetailAsync(adminRole.Id, _callerId);

        Assert.False(result.Value.CanManage);
        Assert.True(result.Value.CanEditDescription);
    }

    [Fact]
    public async Task GetRoleDetail_DefaultAdminWithoutRolesManage_CannotChangeAnyRole()
    {
        // The seeded Admin holds roles.view but not roles.manage. The authority rule alone would
        // allow the User role (rank 2 > 1, no permissions) and the description of the held Admin
        // role, but every role mutation endpoint requires roles.manage, so both flags are false.
        var adminDefaults = AppRoles.Definitions.Single(d => d.Name == AppRoles.Admin).DefaultPermissions.ToArray();
        Assert.DoesNotContain(AppPermissions.Roles.Manage, adminDefaults);
        var adminRole = SeedCallerAsAdmin(adminDefaults);
        _roleManager.FindByIdAsync(adminRole.Id.ToString()).Returns(adminRole);
        SetupClaims(adminRole, adminDefaults);
        var userRole = TestRoles.Create(AppRoles.User);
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
        var superuserRole = TestRoles.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        _roleManager.FindByIdAsync(superuserRole.Id.ToString()).Returns(superuserRole);

        var result = await _sut.GetRoleDetailAsync(superuserRole.Id, _callerId);

        Assert.False(result.Value.CanManage);
        Assert.True(result.Value.CanEditDescription);
    }

    [Fact]
    public async Task GetRoleDetail_SuperuserViewingAdminRole_CanManage()
    {
        TestRoles.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        var adminRole = TestRoles.Create(AppRoles.Admin);
        _roleManager.FindByIdAsync(adminRole.Id.ToString()).Returns(adminRole);
        SetupClaims(adminRole, AppPermissions.Users.View);

        var result = await _sut.GetRoleDetailAsync(adminRole.Id, _callerId);

        Assert.True(result.Value.CanManage);
        Assert.True(result.Value.CanEditDescription);
    }

    [Fact]
    public async Task GetRoleDetail_GrantsAllCustomRole_CallerWithoutWildcard_CannotManage()
    {
        // Rank alone passes (2 > 0) and the role stores no claims. The role grants the wildcard,
        // which also covers permissions added later, so holding every listed permission
        // (roles.manage included) is not enough.
        SeedCallerAsAdmin(AppPermissions.All.ToArray());
        var role = SetupGrantsAllCustomRole();

        var result = await _sut.GetRoleDetailAsync(role.Id, _callerId);

        Assert.True(result.Value.GrantsAllPermissions);
        // The wildcard is an authority requirement only; it never appears as a stored permission
        Assert.Empty(result.Value.Permissions);
        Assert.False(result.Value.CanManage);
        Assert.False(result.Value.CanEditDescription);
    }

    [Fact]
    public async Task GetRoleDetail_GrantsAllCustomRole_SuperuserCaller_CanManage()
    {
        TestRoles.SeedAssigned(_dbContext, _callerId, AppRoles.Superuser);
        var role = SetupGrantsAllCustomRole();

        var result = await _sut.GetRoleDetailAsync(role.Id, _callerId);

        Assert.True(result.Value.CanManage);
        Assert.True(result.Value.CanEditDescription);
    }

    #endregion
}
