using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Cookies;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Avatar;
using MyProject.Application.Features.Email;
using MyProject.Application.Features.FileStorage;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Caching.Services;
using MyProject.Infrastructure.Features.Admin.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Email.Options;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Parity matrix pinning the single-tenant authority outcomes of these consumers of the role
/// authority seam: the claims restored onto a legacy or platform request principal, the <c>/users/me</c> permission list, role hierarchy
/// allow/deny decisions and the permission escalation guard behind role set-permissions (the
/// role-assignment escalation is pinned by the user role-assignment rows). Expected values are literals so
/// any behaviour drift in the resolver or these consumers fails here. Role management
/// authority (<see cref="RoleManagementService"/>: rank, held permissions and held role ids)
/// is pinned in <see cref="RoleManagementServiceTests"/>; the read-model rows below pin that
/// what the role list and detail report (lock reason, grantable permissions, rank ranges)
/// matches what the role mutations then accept or refuse, over real Identity role storage, and the
/// user role-assignment rows pin the same for <c>canAssign</c>/<c>canRemove</c> against role
/// assignment and removal.
/// <para>
/// Role membership exists only as <c>UserRoles</c> rows pointing at the seeded roles, so every
/// outcome is computed through <see cref="RoleAuthorityResolver"/>; on <c>UserManager</c> only the
/// final save of an assignment or removal is stubbed, and it discards the row change. The case-collision tests add unassigned roles that share an
/// assigned role's name or differ from it only by case while carrying extra claims, rank or
/// platform-operator authority, pinning that authority is joined by role id and never by role name.
/// </para>
/// <para>
/// Scope rows pin the platform-operator predicate and the effective-permission filter: only a
/// platform-scope role that grants all permissions yields the wildcard (a grants-all flag on a
/// tenant-scope role grants nothing), and platform-scope permissions stored on a tenant-scope
/// role are dropped everywhere.
/// </para>
/// </summary>
public class RoleAuthorityParityTests : IDisposable
{
    private const string CustomRoleName = "Auditor";

    /// <summary>A tenant-scope custom role flagged to grant all permissions; the flag is inert.</summary>
    private const string GrantsAllTenantRoleName = "LegacyRoot";

    /// <summary>A platform-scope custom role that grants all permissions: a platform operator.</summary>
    private const string PlatformOperatorRoleName = "Operator";

    /// <summary>A tenant-scope custom role with platform permissions stored before roles had a scope.</summary>
    private const string PlatformClaimsRoleName = "LegacyJobs";

    private static readonly string[] AdminPermissions =
    [
        AppPermissions.Users.View,
        AppPermissions.Users.Manage,
        AppPermissions.Users.AssignRoles,
        AppPermissions.Roles.View
    ];

    private static readonly string[] CustomPermissions =
    [
        AppPermissions.Users.ViewPii,
        AppPermissions.Users.View
    ];

    /// <summary>A rank-150 custom role that may manage roles, below Admin and above User.</summary>
    private const string StewardRoleName = "Steward";

    private const int StewardRank = 150;

    private static readonly string[] StewardPermissions =
    [
        AppPermissions.Users.View,
        AppPermissions.Users.Manage,
        AppPermissions.Roles.View,
        AppPermissions.Roles.Manage
    ];

    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MyProjectDbContext _dbContext;
    private readonly FakeTimeProvider _timeProvider;
    private readonly IOptions<AuthenticationOptions> _authOptions;
    private readonly Dictionary<string, ApplicationRole> _roles;

    public RoleAuthorityParityTests()
    {
        _userManager = IdentityMockHelpers.CreateMockUserManager();
        _dbContext = TestDbContextFactory.Create();
        _timeProvider = new FakeTimeProvider(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
        _authOptions = Options.Create(new AuthenticationOptions
        {
            Jwt = new AuthenticationOptions.JwtOptions
            {
                Key = "ThisIsATestSigningKeyThatIsAtLeast64CharactersLongForTestFixtures!",
                Issuer = "test-issuer",
                Audience = "test-audience"
            }
        });

        _roles = new Dictionary<string, ApplicationRole>
        {
            [AppRoles.Superuser] = SeedRole(AppRoles.Superuser),
            [AppRoles.Admin] = SeedRole(AppRoles.Admin, AdminPermissions),
            [AppRoles.User] = SeedRole(AppRoles.User),
            [CustomRoleName] = SeedRole(CustomRoleName, CustomPermissions),
            [GrantsAllTenantRoleName] = SeedRole(GrantsAllTenantRoleName, [AppPermissions.Users.View],
                grantsAll: true),
            [PlatformOperatorRoleName] = SeedRole(PlatformOperatorRoleName, grantsAll: true,
                scope: RoleScope.Platform),
            [PlatformClaimsRoleName] = SeedRole(PlatformClaimsRoleName,
                [AppPermissions.Users.View, AppPermissions.Jobs.View, AppPermissions.OAuthProviders.Manage]),
            [StewardRoleName] = SeedRole(StewardRoleName, StewardPermissions, rank: StewardRank)
        };
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _userManager.Dispose();
    }

    /// <summary>The role sets covered by the matrix, keyed by a readable label.</summary>
    private static readonly Dictionary<string, string[]> RoleSets = new()
    {
        ["Superuser"] = [AppRoles.Superuser],
        ["Admin"] = [AppRoles.Admin],
        ["User"] = [AppRoles.User],
        ["Custom"] = [CustomRoleName],
        ["AdminCustom"] = [AppRoles.Admin, CustomRoleName],
        ["GrantsAllTenant"] = [GrantsAllTenantRoleName],
        ["PlatformOperator"] = [PlatformOperatorRoleName],
        ["TenantPlatformClaims"] = [PlatformClaimsRoleName],
        ["Steward"] = [StewardRoleName],
        ["AdminSteward"] = [AppRoles.Admin, StewardRoleName],
        ["None"] = []
    };

    #region Request principal claims

    public static TheoryData<string, string[]> TokenPermissionCases => new()
    {
        { "Superuser", [AppPermissions.Wildcard] },
        { "Admin", ["users.view", "users.manage", "users.assign_roles", "roles.view"] },
        { "User", [] },
        { "Custom", ["users.view_pii", "users.view"] },
        { "AdminCustom", ["users.view", "users.manage", "users.assign_roles", "roles.view", "users.view_pii"] },
        { "GrantsAllTenant", ["users.view"] },
        { "PlatformOperator", [AppPermissions.Wildcard] },
        { "TenantPlatformClaims", ["users.view"] },
        { "None", [] }
    };

    [Theory]
    [MemberData(nameof(TokenPermissionCases))]
    public async Task LegacyRequest_PermissionClaims_MatchBaseline(string roleSet, string[] expected)
    {
        var user = CreateUser(roleSet);

        var principal = await RestoreAsync(user, RequestScopeKind.Legacy);

        var permissions = principal.Claims
            .Where(c => c.Type == AppPermissions.ClaimType)
            .Select(c => c.Value)
            .ToList();
        Assert.Equal(permissions.Count, permissions.Distinct().Count());
        Assert.Equal(expected.Order(StringComparer.Ordinal), permissions.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("Superuser")]
    [InlineData("Admin")]
    [InlineData("User")]
    [InlineData("Custom")]
    [InlineData("AdminCustom")]
    [InlineData("GrantsAllTenant")]
    [InlineData("PlatformOperator")]
    [InlineData("TenantPlatformClaims")]
    [InlineData("None")]
    public async Task LegacyRequest_RoleClaims_MatchAssignedRoleNames(string roleSet)
    {
        var user = CreateUser(roleSet);

        var principal = await RestoreAsync(user, RequestScopeKind.Legacy);

        var roles = principal.Claims.Where(c => c.Type == ClaimTypes.Role).Select(c => c.Value);
        Assert.Equal(RoleSets[roleSet].Order(StringComparer.Ordinal), roles.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("Superuser", true)]
    [InlineData("Admin", false)]
    [InlineData("User", false)]
    [InlineData("Custom", false)]
    [InlineData("AdminCustom", false)]
    [InlineData("GrantsAllTenant", false)]
    [InlineData("PlatformOperator", true)]
    [InlineData("TenantPlatformClaims", false)]
    [InlineData("None", false)]
    public async Task PlatformRequest_SeesOnlyPlatformRolesAndExpandedPlatformPermissions(string roleSet, bool isOperator)
    {
        var user = CreateUser(roleSet);

        var principal = await RestoreAsync(user, RequestScopeKind.Platform);

        var roles = principal.Claims.Where(c => c.Type == ClaimTypes.Role).Select(c => c.Value);
        var permissions = principal.Claims.Where(c => c.Type == AppPermissions.ClaimType).Select(c => c.Value);
        Assert.Equal(isOperator ? RoleSets[roleSet] : [], roles);
        Assert.Equal(isOperator ? AppPermissions.Platform.Order(StringComparer.Ordinal) : [],
            permissions.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(AppPermissions.Wildcard, permissions);
    }

    [Fact]
    public async Task PlatformRequest_CustomPlatformRole_DropsTenantScopePermissions()
    {
        var user = CreateUser("Custom");
        var platform = SeedRole("Diagnostics", [AppPermissions.Jobs.View, AppPermissions.Users.ViewPii],
            scope: RoleScope.Platform);
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = user.Id, RoleId = platform.Id });
        _dbContext.SaveChanges();

        var principal = await RestoreAsync(user, RequestScopeKind.Platform);

        Assert.Equal(["Diagnostics"], principal.Claims.Where(c => c.Type == ClaimTypes.Role).Select(c => c.Value));
        Assert.Equal([AppPermissions.Jobs.View],
            principal.Claims.Where(c => c.Type == AppPermissions.ClaimType).Select(c => c.Value));
    }

    [Theory]
    [InlineData(RequestScopeKind.Public)]
    [InlineData(RequestScopeKind.Account)]
    [InlineData(RequestScopeKind.Workspace)]
    [InlineData(null)]
    public async Task OtherRequests_CarryNoAuthority_EvenForAnOperator(RequestScopeKind? kind)
    {
        var user = CreateUser("Superuser");

        var principal = await RestoreAsync(user, kind);

        Assert.DoesNotContain(principal.Claims, c => c.Type is ClaimTypes.Role or AppPermissions.ClaimType);
    }

    #endregion

    #region /users/me

    public static TheoryData<string, string[]> CurrentUserPermissionCases => new()
    {
        // A platform operator expands to the full catalogue; the wildcard is never exposed.
        { "Superuser", AppPermissions.All.ToArray() },
        { "Admin", ["users.view", "users.manage", "users.assign_roles", "roles.view"] },
        { "User", [] },
        { "Custom", ["users.view_pii", "users.view"] },
        { "AdminCustom", ["users.view", "users.manage", "users.assign_roles", "roles.view", "users.view_pii"] },
        { "GrantsAllTenant", ["users.view"] },
        { "PlatformOperator", AppPermissions.All.ToArray() },
        { "TenantPlatformClaims", ["users.view"] },
        { "None", [] }
    };

    [Theory]
    [MemberData(nameof(CurrentUserPermissionCases))]
    public async Task CurrentUser_Permissions_MatchBaseline(string roleSet, string[] expected)
    {
        var user = CreateUser(roleSet);
        var userContext = Substitute.For<IUserContext>();
        userContext.UserId.Returns(user.Id);
        _userManager.GetLoginsAsync(user).Returns(new List<UserLoginInfo>());
        var sut = CreateUserService(userContext);

        var result = await sut.GetCurrentUserAsync();

        Assert.True(result.IsSuccess);
        var permissions = result.Value.Permissions;
        Assert.DoesNotContain(AppPermissions.Wildcard, permissions);
        Assert.Equal(permissions.Count, permissions.Distinct().Count());
        Assert.Equal(expected.Order(StringComparer.Ordinal), permissions.Order(StringComparer.Ordinal));
        Assert.Equal(RoleSets[roleSet].Order(StringComparer.Ordinal),
            result.Value.Roles.Order(StringComparer.Ordinal));
    }

    #endregion

    #region Hierarchy

    public static TheoryData<string, string, bool> HierarchyCases => new()
    {
        // Ranks today: Superuser 300, Admin 200, User 100, custom 0, Admin+custom 200, none 0.
        // A caller may manage a target only with a strictly higher rank.
        { "Superuser", "Superuser", false },
        { "Superuser", "Admin", true },
        { "Superuser", "User", true },
        { "Superuser", "Custom", true },
        { "Superuser", "AdminCustom", true },
        { "Superuser", "None", true },
        { "Admin", "Superuser", false },
        { "Admin", "Admin", false },
        { "Admin", "User", true },
        { "Admin", "Custom", true },
        { "Admin", "AdminCustom", false },
        { "Admin", "None", true },
        { "User", "Superuser", false },
        { "User", "Admin", false },
        { "User", "User", false },
        { "User", "Custom", true },
        { "User", "AdminCustom", false },
        { "User", "None", true },
        { "Custom", "Superuser", false },
        { "Custom", "Admin", false },
        { "Custom", "User", false },
        { "Custom", "Custom", false },
        { "Custom", "AdminCustom", false },
        { "Custom", "None", false },
        { "AdminCustom", "Superuser", false },
        { "AdminCustom", "Admin", false },
        { "AdminCustom", "User", true },
        { "AdminCustom", "Custom", true },
        { "AdminCustom", "AdminCustom", false },
        { "AdminCustom", "None", true },
        { "None", "Superuser", false },
        { "None", "Admin", false },
        { "None", "User", false },
        { "None", "Custom", false },
        { "None", "AdminCustom", false },
        { "None", "None", false },
        // Rank is independent of the operator predicate: a rank-0 operator manages nobody, and
        // any higher rank may manage it
        { "PlatformOperator", "User", false },
        { "Admin", "PlatformOperator", true },
        { "Admin", "GrantsAllTenant", true }
    };

    [Theory]
    [MemberData(nameof(HierarchyCases))]
    public async Task Hierarchy_UnlockOutcome_MatchesBaseline(string callerSet, string targetSet, bool allowed)
    {
        var caller = CreateUser(callerSet);
        var target = CreateUser(targetSet);
        _dbContext.Users.Add(target);
        await _dbContext.SaveChangesAsync();
        var sut = CreateAdminService();

        var result = await sut.UnlockUserAsync(caller.Id, target.Id);

        if (allowed && callerSet == "User")
        {
            Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        }
        else if (allowed)
        {
            Assert.True(result.IsSuccess);
        }
        else
        {
            Assert.True(result.IsFailure);
            Assert.Equal(ErrorMessages.Admin.HierarchyInsufficient, result.Error);
        }
    }

    #endregion

    #region Escalation guard

    public static TheoryData<string, string, bool> EscalationCases => new()
    {
        { "Superuser", AppPermissions.Wildcard, true },
        { "Superuser", AppPermissions.Jobs.Manage, true },
        { "Admin", AppPermissions.Wildcard, false },
        { "Admin", AppPermissions.Users.Manage, true },
        { "Admin", AppPermissions.Jobs.View, false },
        { "User", AppPermissions.Users.View, false },
        { "Admin", AppPermissions.Users.ViewPii, false },
        { "Custom", AppPermissions.Users.ViewPii, true },
        { "Custom", AppPermissions.Users.Manage, false },
        { "AdminCustom", AppPermissions.Users.ViewPii, true },
        { "AdminCustom", AppPermissions.Users.Manage, true },
        { "AdminCustom", AppPermissions.Wildcard, false },
        { "GrantsAllTenant", AppPermissions.Wildcard, false },
        { "GrantsAllTenant", AppPermissions.Users.Manage, false },
        { "GrantsAllTenant", AppPermissions.Users.View, true },
        { "PlatformOperator", AppPermissions.Wildcard, true },
        { "PlatformOperator", AppPermissions.Jobs.Manage, true },
        { "TenantPlatformClaims", AppPermissions.Jobs.View, false },
        { "TenantPlatformClaims", AppPermissions.OAuthProviders.Manage, false },
        { "TenantPlatformClaims", AppPermissions.Users.View, true },
        { "None", AppPermissions.Users.View, false }
    };

    [Theory]
    [MemberData(nameof(EscalationCases))]
    public async Task EscalationGuard_HeldSet_MatchesBaseline(string callerSet, string required, bool allowed)
    {
        var caller = CreateUser(callerSet);
        var sut = CreateEscalationGuard();

        var result = await sut.EnsureCallerHoldsAllAsync(caller.Id, [required], ErrorMessages.Roles.CannotGrantUnheldPermission);

        Assert.Equal(allowed, result.IsSuccess);
    }

    #endregion

    #region Case collision

    [Fact]
    public async Task LegacyRequest_RoleNameCollision_DoesNotLeakClaimsOfUnassignedRoles()
    {
        // A role whose name differs only by case, and a same-named role (as a future tenant
        // would create), both carry authority the user does not hold. Only the assigned role's
        // id may contribute: name-based joins would leak the wildcard and users.manage.
        var user = CreateUser("Custom");
        SeedRole(CustomRoleName.ToLowerInvariant(), grantsAll: true, scope: RoleScope.Platform);
        SeedRole(CustomRoleName, permissions: [AppPermissions.Users.Manage]);
        var principal = await RestoreAsync(user, RequestScopeKind.Legacy);

        var permissions = principal.Claims.Where(c => c.Type == AppPermissions.ClaimType).Select(c => c.Value);
        Assert.Equal(CustomPermissions.Order(StringComparer.Ordinal), permissions.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task CurrentUser_RoleNameCollision_DoesNotLeakClaimsOfUnassignedRoles()
    {
        var user = CreateUser("Custom");
        SeedRole(CustomRoleName.ToUpperInvariant(), grantsAll: true, scope: RoleScope.Platform);
        SeedRole(CustomRoleName, permissions: [AppPermissions.Users.Manage]);
        var userContext = Substitute.For<IUserContext>();
        userContext.UserId.Returns(user.Id);
        _userManager.GetLoginsAsync(user).Returns(new List<UserLoginInfo>());
        var sut = CreateUserService(userContext);

        var result = await sut.GetCurrentUserAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal(CustomPermissions.Order(StringComparer.Ordinal),
            result.Value.Permissions.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Hierarchy_RoleNameCollision_UsesAssignedRoleRankOnly()
    {
        // The caller holds a rank-0 custom role; a same-named rank-300 role exists but is not
        // assigned. The caller must stay at rank 0 and be denied over a User target.
        var caller = CreateUser("Custom");
        var shadow = SeedRole(CustomRoleName);
        shadow.Rank = 300;
        _dbContext.SaveChanges();
        var target = CreateUser("User");
        _dbContext.Users.Add(target);
        await _dbContext.SaveChangesAsync();
        var sut = CreateAdminService();

        var result = await sut.UnlockUserAsync(caller.Id, target.Id);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.HierarchyInsufficient, result.Error);
    }

    #endregion

    #region Role read models

    /// <summary>The callers of the read-model rows: with and without roles.manage, at every rank.</summary>
    private static readonly string[] ReadModelCallers =
        ["Superuser", "Admin", "Steward", "AdminSteward", "Custom", "User", "None"];

    /// <summary>Every seeded role, as named in the fixture.</summary>
    private static readonly string[] ReadModelRoles =
    [
        AppRoles.Superuser, AppRoles.Admin, AppRoles.User, CustomRoleName, GrantsAllTenantRoleName,
        PlatformOperatorRoleName, PlatformClaimsRoleName, StewardRoleName
    ];

    public static TheoryData<string, string> ReadModelPairs()
    {
        var data = new TheoryData<string, string>();
        foreach (var caller in ReadModelCallers)
        {
            foreach (var role in ReadModelRoles)
            {
                data.Add(caller, role);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ReadModelPairs))]
    public async Task RoleReadModel_ListAgreesWithDetailAndTheMutationOutcomeMatches(string callerSet, string roleName)
    {
        var caller = CreateUser(callerSet);
        var role = _roles[roleName];
        var roleService = CreateRoleManagementService();

        var detail = (await roleService.GetRoleDetailAsync(role.Id, caller.Id)).Value;
        var listed = (await CreateAdminService().GetRolesAsync(caller.Id)).Single(r => r.Id == role.Id);

        Assert.Equal((detail.CanManage, detail.CanEditDescription, detail.HeldByCaller, detail.LockReason),
            (listed.CanManage, listed.CanEditDescription, listed.HeldByCaller, listed.LockReason));
        Assert.Equal(detail.MissingPermissions, listed.MissingPermissions);
        Assert.Equal(detail.CanManage, detail.LockReason is null);
        Assert.DoesNotContain(AppPermissions.Wildcard, detail.MissingPermissions);
        Assert.DoesNotContain(AppPermissions.Wildcard, detail.GrantablePermissions);

        var probe = await ProbeAuthorityAsync(roleService, detail, caller.Id);
        if (probe is null)
        {
            // Only a held platform-operator system role has no mutation that reaches the rule, and
            // nobody outranks its holder
            Assert.Equal(RoleLockReason.RankEqualsCaller, detail.LockReason);
            return;
        }

        switch (detail.LockReason)
        {
            case null:
                Assert.True(probe.IsSuccess);
                break;
            case RoleLockReason.RankAboveCaller or RoleLockReason.RankEqualsCaller:
                Assert.Equal(ErrorMessages.Roles.RankInsufficient, probe.Error);
                Assert.Equal(ErrorType.Validation, probe.ErrorType);
                break;
            case RoleLockReason.PermissionsNotHeld:
                Assert.Equal(ErrorMessages.Roles.TargetPermissionsUnheld, probe.Error);
                Assert.Equal(ErrorType.Forbidden, probe.ErrorType);
                break;
            case RoleLockReason.RolesManageNotHeld:
                // An endpoint-level lock: the service rule passes, and the mutation endpoints refuse
                // the caller for lacking roles.manage (AdminControllerTests)
                Assert.DoesNotContain(AppPermissions.Roles.Manage, StoredPermissionsOf(callerSet));
                Assert.True(probe.IsSuccess);
                break;
            default:
                Assert.Fail($"Unexpected lock reason {detail.LockReason}");
                break;
        }
    }

    public static TheoryData<string, string> GrantableCases => new()
    {
        { "Superuser", CustomRoleName },
        { "Superuser", AppRoles.Admin },
        { "Superuser", PlatformClaimsRoleName },
        { "Steward", AppRoles.User },
        { "AdminSteward", PlatformClaimsRoleName },
        { "AdminSteward", StewardRoleName }
    };

    [Theory]
    [MemberData(nameof(GrantableCases))]
    public async Task GrantablePermissions_MatchWhatSetPermissionsAccepts(string callerSet, string roleName)
    {
        var caller = CreateUser(callerSet);
        var role = _roles[roleName];
        var roleService = CreateRoleManagementService();
        var detail = (await roleService.GetRoleDetailAsync(role.Id, caller.Id)).Value;
        Assert.True(detail.CanManage);

        foreach (var permission in AppPermissions.All)
        {
            var result = await roleService.SetRolePermissionsAsync(role.Id,
                new SetRolePermissionsInput([.. detail.Permissions, permission]), caller.Id);

            if (detail.GrantablePermissions.Contains(permission))
            {
                Assert.True(result.IsSuccess, $"{permission} is grantable but was refused: {result.Error?.Code}");
            }
            else
            {
                Assert.Contains(result.Error, new[]
                {
                    ErrorMessages.Roles.CannotGrantUnheldPermission,
                    ErrorMessages.Roles.PlatformPermissionNotAssignable
                });
            }
        }
    }

    [Fact]
    public async Task GrantablePermissions_PlatformOperatorRole_IsEmptyAndItsPermissionsAreFixed()
    {
        var caller = CreateUser("Superuser");
        var role = _roles[PlatformOperatorRoleName];
        var roleService = CreateRoleManagementService();

        var detail = (await roleService.GetRoleDetailAsync(role.Id, caller.Id)).Value;
        var result = await roleService.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.Users.View]), caller.Id);

        Assert.True(detail.CanManage);
        Assert.Empty(detail.GrantablePermissions);
        Assert.Equal(ErrorMessages.Roles.PlatformOperatorPermissionsFixed, result.Error);
    }

    public static TheoryData<string, string> RankRangeCases => new()
    {
        // Below the ceiling the caller's rank bounds the range; at the ceiling the tenant range wins
        { "Superuser", "roles_rank_out_of_range" },
        { "AdminSteward", "roles_rank_insufficient" },
        { "Steward", "roles_rank_insufficient" }
    };

    [Theory]
    [MemberData(nameof(RankRangeCases))]
    public async Task RankRange_MaxIsAcceptedAndOneMoreIsRefused(string callerSet, string refusalCode)
    {
        var caller = CreateUser(callerSet);
        var role = SeedRole("Probe");
        var roleService = CreateRoleManagementService();

        var range = (await roleService.GetRoleDetailAsync(role.Id, caller.Id)).Value.RankRange;
        Assert.NotNull(range);

        var above = await roleService.UpdateRoleAsync(role.Id, new UpdateRoleInput(null, null, range.Max + 1), caller.Id);
        var atMax = await roleService.UpdateRoleAsync(role.Id, new UpdateRoleInput(null, null, range.Max), caller.Id);

        Assert.Equal(refusalCode, above.Error?.Code);
        Assert.True(atMax.IsSuccess);
    }

    public static TheoryData<string, int?, string> NewRoleRankRangeCases => new()
    {
        { "Superuser", 299, "roles_rank_out_of_range" },
        { "AdminSteward", 199, "roles_rank_insufficient" },
        { "Steward", 149, "roles_rank_insufficient" },
        { "User", 99, "roles_rank_insufficient" },
        // Rank 0: only rank 0 can be created, and it always can
        { "Custom", null, "roles_rank_insufficient" },
        { "None", null, "roles_rank_insufficient" }
    };

    [Theory]
    [MemberData(nameof(NewRoleRankRangeCases))]
    public async Task NewRoleRankRange_MaxIsAcceptedAndOneMoreIsRefused(string callerSet, int? expectedMax,
        string refusalCode)
    {
        var caller = CreateUser(callerSet);
        var roleService = CreateRoleManagementService();

        var range = (await roleService.GetCallerAuthorityAsync(caller.Id)).NewRoleRankRange;
        Assert.Equal(expectedMax, range?.Max);
        var max = range?.Max ?? 0;

        var above = await roleService.CreateRoleAsync(new CreateRoleInput("Above", null, max + 1), caller.Id);
        var atMax = await roleService.CreateRoleAsync(new CreateRoleInput("AtMax", null, max), caller.Id);

        Assert.Equal(refusalCode, above.Error?.Code);
        Assert.True(atMax.IsSuccess);
    }

    /// <summary>
    /// Runs the role mutation that reaches the role authority rule with nothing else in the way:
    /// a rename for a custom role (never exempt), a description edit for an unheld system role, and
    /// saving back the current permissions of a held system role. A held platform-operator system
    /// role has none (its rename, rank and permissions are fixed and its description is exempt).
    /// </summary>
    private static async Task<Result?> ProbeAuthorityAsync(RoleManagementService roleService,
        RoleDetailOutput detail, Guid callerId)
    {
        if (!detail.IsSystem)
        {
            return await roleService.UpdateRoleAsync(detail.Id,
                new UpdateRoleInput($"{detail.Name}Renamed", null, null), callerId);
        }

        if (!detail.HeldByCaller)
        {
            return await roleService.UpdateRoleAsync(detail.Id, new UpdateRoleInput(null, "Probe", null), callerId);
        }

        if (!detail.GrantsAllPermissions)
        {
            return await roleService.SetRolePermissionsAsync(detail.Id,
                new SetRolePermissionsInput(detail.Permissions), callerId);
        }

        return null;
    }

    /// <summary>The permission claims stored on the roles of a role set.</summary>
    private static IEnumerable<string> StoredPermissionsOf(string roleSet)
        => RoleSets[roleSet].SelectMany(name => name switch
        {
            AppRoles.Admin => AdminPermissions,
            CustomRoleName => CustomPermissions,
            StewardRoleName => StewardPermissions,
            _ => []
        });

    #endregion

    #region User role assignment read model

    /// <summary>Callers of the assignment rows: with users.assign_roles at every rank, and without it.</summary>
    private static readonly string[] AssignmentCallers =
        ["Superuser", "Admin", "AdminCustom", "AdminSteward", "Steward", "User", "None"];

    /// <summary>Targets of the assignment rows; <c>Self</c> is the caller.</summary>
    private static readonly string[] AssignmentTargets =
        ["Self", "User", "Custom", "Admin", "AdminCustom", "PlatformOperator", "None"];

    public static TheoryData<string, string, bool> AssignmentCases()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var caller in AssignmentCallers)
        {
            foreach (var target in AssignmentTargets)
            {
                data.Add(caller, target, true);
                data.Add(caller, target, false);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AssignmentCases))]
    public async Task RoleAssignmentReadModel_AssignOutcomeMatches(string callerSet, string targetSet,
        bool targetEmailConfirmed)
    {
        var (caller, target) = CreateCallerAndTarget(callerSet, targetSet);
        target.EmailConfirmed = targetEmailConfirmed;
        _userManager.UpdateAsync(Arg.Any<ApplicationUser>()).Returns(_ => DiscardRoleRowChanges());
        var sut = CreateAdminService();

        var view = (await sut.GetUserRoleAssignmentAsync(caller.Id, target.Id)).Value;

        if (!StoredPermissionsOf(callerSet).Contains(AppPermissions.Users.AssignRoles) && callerSet != "Superuser")
        {
            // An endpoint-level lock: nothing is listed to assign
            Assert.Empty(view.AssignableRoles);
            return;
        }

        var callerHoldsWildcard = callerSet == "Superuser";
        foreach (var role in view.AssignableRoles)
        {
            var stored = _roles.Values.Single(r => r.Id == role.Id);
            if (RoleAuthorityRules.IsPlatformOperatorRole(stored.Scope, stored.GrantsAllPermissions)
                && (!callerHoldsWildcard || stored.Name == AppRoles.Superuser))
            {
                // An operator role is never assignable without the wildcard, and the seeded operator
                // role sits at the top rank, which nobody is above
                Assert.False(role.CanAssign, $"{role.Name} must not be assignable by {callerSet}");
            }

            var result = await sut.AssignRoleAsync(caller.Id, target.Id, new AssignRoleInput(role.Name));
            var context = $"{callerSet} -> {targetSet}, {role.Name}: {role.LockReason}";

            // The stable-id route runs the same checks, so it reaches the same outcome
            var byId = await sut.AssignRoleByIdAsync(caller.Id, target.Id, role.Id);
            Assert.True((result.Error, result.ErrorType) == (byId.Error, byId.ErrorType),
                $"{context} by id was {byId.Error?.Code}");

            Assert.Equal(role.CanAssign, role.LockReason is null);
            switch (role.LockReason)
            {
                case null:
                    Assert.True(result.IsSuccess, $"{context} was refused with {result.Error?.Code}");
                    break;
                case RoleAssignmentLockReason.SelfAssignment or RoleAssignmentLockReason.TargetNotOutranked:
                    Assert.Equal(ErrorMessages.Admin.HierarchyInsufficient, result.Error);
                    break;
                case RoleAssignmentLockReason.RankAboveCaller or RoleAssignmentLockReason.RankEqualsCaller:
                    Assert.Equal(ErrorMessages.Admin.RoleAssignAboveRank, result.Error);
                    break;
                case RoleAssignmentLockReason.PermissionsNotHeld:
                    Assert.Equal(ErrorMessages.Admin.RoleAssignEscalation, result.Error);
                    Assert.Equal(ErrorType.Forbidden, result.ErrorType);
                    break;
                case RoleAssignmentLockReason.EmailNotVerified:
                    Assert.Equal(ErrorMessages.Admin.EmailVerificationRequired, result.Error);
                    break;
                default:
                    Assert.Fail($"Unexpected lock reason in {context}");
                    break;
            }
        }
    }

    public static TheoryData<string, string> RemovalCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var caller in AssignmentCallers)
        {
            foreach (var target in AssignmentTargets)
            {
                data.Add(caller, target);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RemovalCases))]
    public async Task RoleAssignmentReadModel_RemoveOutcomeMatches(string callerSet, string targetSet)
    {
        var (caller, target) = CreateCallerAndTarget(callerSet, targetSet);
        _userManager.UpdateAsync(Arg.Any<ApplicationUser>()).Returns(_ => DiscardRoleRowChanges());
        var sut = CreateAdminService();

        var view = (await sut.GetUserRoleAssignmentAsync(caller.Id, target.Id)).Value;

        // Matched by id against the resolved authority
        Assert.Equal(RoleSets[targetSet == "Self" ? callerSet : targetSet].Order(StringComparer.Ordinal),
            view.CurrentRoles.Select(r => r.Name).Order(StringComparer.Ordinal));

        foreach (var role in view.CurrentRoles)
        {
            var context = $"{callerSet} -> {targetSet}, {role.Name}: {role.LockReason}";
            Assert.Equal(role.CanRemove, role.LockReason is null);

            if (role.LockReason == RoleAssignmentLockReason.AssignRolesNotHeld)
            {
                // An endpoint-level lock: the removal endpoint refuses the caller (AdminControllerTests)
                Assert.DoesNotContain(AppPermissions.Users.AssignRoles, StoredPermissionsOf(callerSet));
                continue;
            }

            var result = await sut.RemoveRoleAsync(caller.Id, target.Id, role.Name);

            // The stable-id route runs the same checks, so it reaches the same outcome
            var byId = await sut.RemoveRoleByIdAsync(caller.Id, target.Id, role.Id);
            Assert.True((result.Error, result.ErrorType) == (byId.Error, byId.ErrorType),
                $"{context} by id was {byId.Error?.Code}");

            switch (role.LockReason)
            {
                case null:
                    // The last-operator guard is mutation-only: a pre-check would race it
                    Assert.True(result.IsSuccess || result.Error == ErrorMessages.Admin.LastRoleHolder,
                        $"{context} was refused with {result.Error?.Code}");
                    break;
                case RoleAssignmentLockReason.SelfAssignment:
                    Assert.Equal(ErrorMessages.Admin.RoleSelfRemove, result.Error);
                    break;
                case RoleAssignmentLockReason.TargetNotOutranked:
                    Assert.Equal(ErrorMessages.Admin.HierarchyInsufficient, result.Error);
                    break;
                case RoleAssignmentLockReason.RankAboveCaller or RoleAssignmentLockReason.RankEqualsCaller:
                    Assert.Equal(ErrorMessages.Admin.RoleRemoveAboveRank, result.Error);
                    break;
                default:
                    Assert.Fail($"Unexpected lock reason in {context}");
                    break;
            }
        }
    }

    private (ApplicationUser Caller, ApplicationUser Target) CreateCallerAndTarget(string callerSet, string targetSet)
    {
        var caller = CreateUser(callerSet);
        return (caller, targetSet == "Self" ? caller : CreateUser(targetSet));
    }

    #endregion

    #region Fixture

    private ApplicationRole SeedRole(string name, string[]? permissions = null, bool grantsAll = false,
        RoleScope? scope = null, int? rank = null)
    {
        var role = TestRoles.Create(name);
        if (rank is { } explicitRank)
        {
            role.Rank = explicitRank;
        }

        if (grantsAll)
        {
            role.GrantsAllPermissions = true;
        }

        if (scope is { } explicitScope)
        {
            role.Scope = explicitScope;
        }

        _dbContext.Roles.Add(role);
        foreach (var permission in permissions ?? [])
        {
            _dbContext.RoleClaims.Add(new IdentityRoleClaim<Guid>
            {
                RoleId = role.Id,
                ClaimType = AppPermissions.ClaimType,
                ClaimValue = permission
            });
        }

        _dbContext.SaveChanges();
        return role;
    }

    private ApplicationUser CreateUser(string roleSet)
    {
        var roleNames = RoleSets[roleSet];
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = $"{roleSet.ToLowerInvariant()}-{Guid.NewGuid():N}@test.com",
            SecurityStamp = "stamp"
        };

        foreach (var name in roleNames)
        {
            _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = user.Id, RoleId = _roles[name].Id });
        }

        _dbContext.SaveChanges();
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        return user;
    }

    /// <summary>
    /// Restores the request principal of a validated token for an endpoint of the given scope (none when null).
    /// The incoming principal also carries stale authority claims, which must never survive.
    /// </summary>
    private async Task<ClaimsPrincipal> RestoreAsync(ApplicationUser user, RequestScopeKind? kind)
    {
        await using var services = new ServiceCollection()
            .AddSingleton<IRoleAuthorityResolver>(new RoleAuthorityResolver(_dbContext))
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.SetEndpoint(new Endpoint(null,
            kind is { } scope ? new EndpointMetadataCollection(new RequestScopeAttribute(scope)) : EndpointMetadataCollection.Empty,
            "probe"));
        var validated = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(ClaimTypes.Role, "Stale"),
            new Claim(AppPermissions.ClaimType, AppPermissions.Wildcard),
            new Claim(AppPermissions.ClaimType, AppPermissions.Users.Manage)
        ], "Bearer"));

        return await RequestAuthority.RestoreAsync(context, validated, user.Id, "security_stamp");
    }

    private PermissionEscalationGuard CreateEscalationGuard() =>
        new(new RoleAuthorityResolver(_dbContext), new SingleTenantContext());

    private UserService CreateUserService(IUserContext userContext) =>
        new(_userManager, userContext, Substitute.ForPartsOf<NoOpHybridCache>(), _dbContext,
            Substitute.For<ICookieService>(), Substitute.For<IAuditService>(),
            Substitute.For<IFileStorageService>(), Substitute.For<IImageProcessingService>(),
            new RoleAuthorityResolver(_dbContext), new SingleTenantContext(), new PlatformOperatorGuard(_dbContext),
            TimeProvider.System, Substitute.For<ILogger<UserService>>());

    private RoleManager<ApplicationRole> CreateRoleManager() => new(
        new RoleStore<ApplicationRole, MyProjectDbContext, Guid>(_dbContext),
        [new RoleValidator<ApplicationRole>()],
        new UpperInvariantLookupNormalizer(),
        new IdentityErrorDescriber(),
        NullLogger<RoleManager<ApplicationRole>>.Instance);

    private RoleManagementService CreateRoleManagementService() =>
        new(CreateRoleManager(), _dbContext, Substitute.For<HybridCache>(), Substitute.For<IAuditService>(),
            CreateEscalationGuard(), new RoleAuthorityResolver(_dbContext), new SingleTenantContext(),
            Substitute.For<ILogger<RoleManagementService>>());

    /// <summary>
    /// Stands in for the store's save of a role assignment or removal and accepts it without
    /// applying it, so every row of a case is evaluated against the same stored state.
    /// </summary>
    private IdentityResult DiscardRoleRowChanges()
    {
        foreach (var entry in _dbContext.ChangeTracker.Entries<IdentityUserRole<Guid>>().ToList())
        {
            entry.State = entry.State == EntityState.Added ? EntityState.Detached : EntityState.Unchanged;
        }

        return IdentityResult.Success;
    }

    private AdminService CreateAdminService() =>
        new(_userManager, CreateRoleManager(), _dbContext,
            Substitute.For<HybridCache>(), _timeProvider, Substitute.For<ITemplatedEmailSender>(),
            new EmailTokenService(_dbContext, _timeProvider, _authOptions), Substitute.For<IAuditService>(),
            new RoleAuthorityResolver(_dbContext), new SingleTenantContext(),
            new PlatformOperatorGuard(_dbContext), Substitute.For<IFileStorageService>(), _authOptions,
            Options.Create(new EmailOptions { FrontendBaseUrl = "https://example.com" }),
            Substitute.For<ILogger<AdminService>>());

    #endregion
}
