using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Email;
using MyProject.Application.Features.FileStorage;
using MyProject.Application.Identity.Constants;
using MyProject.Component.Tests.Fixtures;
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
/// Parity matrix pinning scoped platform authority across its consumers: the principal
/// <see cref="RequestAuthority"/> restores for a platform endpoint, <see cref="RoleAuthorityResolver.ResolvePlatformAsync"/>,
/// the <see cref="PermissionEscalationGuard"/>, and the global user and role-assignment reads and writes of
/// <see cref="AdminService"/>. Expected values are literals, so drift in the resolver or any consumer fails here.
/// <para>
/// Positive authority comes only from explicitly named platform roles carrying named platform permissions. The
/// historical installation roles (<c>Admin</c>, <c>User</c>) and tenant custom roles stay in Identity with their
/// <c>users.*</c> and <c>roles.*</c> grants, a tenant grants-all flag, platform-named claims and even a high rank,
/// and every row pins that none of it grants platform authority, rank, listing or assignability.
/// </para>
/// <para>
/// Role membership exists only as <c>UserRoles</c> rows, so every outcome is computed through
/// <see cref="RoleAuthorityResolver"/>. On <c>UserManager</c> only user lookup and the final save of an assignment
/// or removal are stubbed. Role management placement and detail parity live with
/// <see cref="RoleManagementService"/>'s own suites.
/// </para>
/// </summary>
public class RoleAuthorityParityTests : IDisposable
{
    private const string PlatformAdminRole = "PlatformAdmin";
    private const string PlatformSupportRole = "PlatformSupport";
    private const string PlatformViewerRole = "PlatformViewer";
    private const string PlatformJobsRole = "PlatformJobs";

    /// <summary>A platform role whose stored tenant grants are inert; only its platform grant counts.</summary>
    private const string PlatformMixedRole = "PlatformMixed";

    /// <summary>An unassigned rank-0 platform operator role: assigning or managing it demands the wildcard.</summary>
    private const string OwnerRole = "Owner";

    /// <summary>A historical tenant role flagged to grant all permissions; the flag is inert.</summary>
    private const string LegacyRootRole = "LegacyRoot";

    /// <summary>A historical high-rank tenant role with platform-named claims stored before roles had a scope.</summary>
    private const string LegacyPlatformClaimsRole = "LegacyPlatformClaims";

    private const string Self = "Self";

    private static readonly string[] PlatformAdminPermissions =
    [
        "platform.users.view", "platform.users.manage", "platform.users.assign_roles", "platform.roles.view"
    ];

    private static readonly string[] PlatformSupportPermissions =
        ["platform.users.view", "platform.users.manage", "platform.users.assign_roles"];

    private static readonly string[] PlatformViewerPermissions = ["platform.users.view"];

    private static readonly string[] PlatformJobsPermissions = ["jobs.view", "jobs.manage"];

    private static readonly string[] LegacyAdminPermissions =
        ["users.view", "users.manage", "users.assign_roles", "roles.view"];

    /// <summary>The platform roles in catalog order (rank, highest first, then name).</summary>
    private static readonly string[] PlatformCatalog =
    [
        AppRoles.Superuser, PlatformAdminRole, PlatformSupportRole, PlatformViewerRole, OwnerRole, PlatformJobsRole,
        PlatformMixedRole
    ];

    /// <summary>The historical tenant roles, which never take part in global administration.</summary>
    private static readonly string[] LegacyRoles = [AppRoles.Admin, AppRoles.User, LegacyRootRole, LegacyPlatformClaimsRole];

    /// <summary>The role sets covered by the matrix, keyed by a readable label.</summary>
    private static readonly Dictionary<string, string[]> RoleSets = new()
    {
        ["Operator"] = [AppRoles.Superuser],
        ["PlatformAdmin"] = [PlatformAdminRole],
        ["AdminWithJobs"] = [PlatformAdminRole, PlatformJobsRole],
        ["Support"] = [PlatformSupportRole],
        ["Viewer"] = [PlatformViewerRole],
        ["Jobs"] = [PlatformJobsRole],
        ["Mixed"] = [PlatformMixedRole],
        ["LegacyAdmin"] = [AppRoles.Admin],
        ["LegacyUser"] = [AppRoles.User],
        ["LegacyRoot"] = [LegacyRootRole],
        ["LegacyPlatformClaims"] = [LegacyPlatformClaimsRole],
        ["LegacyAdminPlusViewer"] = [AppRoles.Admin, PlatformViewerRole],
        ["None"] = []
    };

    /// <summary>The platform authority each role set resolves to: rank, platform role names and permissions.</summary>
    private static readonly Dictionary<string, (int Rank, string[] Roles, string[] Permissions)> Expected = new()
    {
        ["Operator"] = (300, [AppRoles.Superuser], [.. AppPermissions.Platform]),
        ["PlatformAdmin"] = (200, [PlatformAdminRole], PlatformAdminPermissions),
        ["AdminWithJobs"] = (200, [PlatformAdminRole, PlatformJobsRole],
            [.. PlatformAdminPermissions, .. PlatformJobsPermissions]),
        ["Support"] = (150, [PlatformSupportRole], PlatformSupportPermissions),
        ["Viewer"] = (100, [PlatformViewerRole], PlatformViewerPermissions),
        ["Jobs"] = (0, [PlatformJobsRole], PlatformJobsPermissions),
        ["Mixed"] = (0, [PlatformMixedRole], ["audit.view"]),
        ["LegacyAdmin"] = (0, [], []),
        ["LegacyUser"] = (0, [], []),
        ["LegacyRoot"] = (0, [], []),
        ["LegacyPlatformClaims"] = (0, [], []),
        ["LegacyAdminPlusViewer"] = (100, [PlatformViewerRole], PlatformViewerPermissions),
        ["None"] = (0, [], [])
    };

    /// <summary>The role sets holding <c>platform.users.assign_roles</c>, named explicitly.</summary>
    private static readonly HashSet<string> AssignRolesHolders = ["Operator", "PlatformAdmin", "AdminWithJobs", "Support"];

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
            [PlatformAdminRole] = SeedRole(PlatformAdminRole, PlatformAdminPermissions, RoleScope.Platform, 200),
            [PlatformSupportRole] = SeedRole(PlatformSupportRole, PlatformSupportPermissions, RoleScope.Platform, 150),
            [PlatformViewerRole] = SeedRole(PlatformViewerRole, PlatformViewerPermissions, RoleScope.Platform, 100),
            [PlatformJobsRole] = SeedRole(PlatformJobsRole, PlatformJobsPermissions, RoleScope.Platform),
            [PlatformMixedRole] = SeedRole(PlatformMixedRole,
                [AppPermissions.Users.Manage, AppPermissions.Users.AssignRoles, AppPermissions.Audit.View],
                RoleScope.Platform),
            [OwnerRole] = SeedRole(OwnerRole, scope: RoleScope.Platform, grantsAll: true),
            [AppRoles.Admin] = SeedRole(AppRoles.Admin, LegacyAdminPermissions),
            [AppRoles.User] = SeedRole(AppRoles.User),
            [LegacyRootRole] = SeedRole(LegacyRootRole, [AppPermissions.Users.View], grantsAll: true),
            [LegacyPlatformClaimsRole] = SeedRole(LegacyPlatformClaimsRole,
                [AppPermissions.PlatformUsers.Manage, AppPermissions.PlatformUsers.AssignRoles, AppPermissions.Jobs.View],
                rank: 250)
        };
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _userManager.Dispose();
    }

    public static TheoryData<string> AllRoleSets() => [.. RoleSets.Keys];

    #region Platform request principal

    [Theory]
    [MemberData(nameof(AllRoleSets))]
    public async Task PlatformRequest_RestoresOnlyNamedPlatformRolesAndGrants(string roleSet)
    {
        var user = CreateUser(roleSet);

        var principal = await RestoreAsync(user, RequestScopeKind.Platform);

        var roles = principal.Claims.Where(c => c.Type == ClaimTypes.Role).Select(c => c.Value).ToList();
        var permissions = principal.Claims.Where(c => c.Type == AppPermissions.ClaimType).Select(c => c.Value).ToList();
        Assert.Equal(Expected[roleSet].Roles.Order(StringComparer.Ordinal), roles.Order(StringComparer.Ordinal));
        Assert.Equal(Expected[roleSet].Permissions.Order(StringComparer.Ordinal), permissions.Order(StringComparer.Ordinal));
        Assert.Equal(permissions.Count, permissions.Distinct().Count());
        Assert.DoesNotContain(AppPermissions.Wildcard, permissions);
        Assert.DoesNotContain("Stale", roles);
    }

    [Theory]
    [MemberData(nameof(AllRoleSets))]
    public async Task ResolvePlatform_MatchesRestoredPrincipalAndRank(string roleSet)
    {
        var user = CreateUser(roleSet);

        var authority = await new RoleAuthorityResolver(_dbContext).ResolvePlatformAsync(user.Id);
        var principal = await RestoreAsync(user, RequestScopeKind.Platform);

        Assert.Equal(Expected[roleSet].Rank, authority.HierarchyRank);
        Assert.Equal(Expected[roleSet].Roles.Select(name => _roles[name].Id).Order(), authority.RoleIds.Order());
        Assert.Equal(
            principal.Claims.Where(c => c.Type == AppPermissions.ClaimType).Select(c => c.Value).Order(StringComparer.Ordinal),
            authority.Permissions.Order(StringComparer.Ordinal));
        Assert.Equal(
            principal.Claims.Where(c => c.Type == ClaimTypes.Role).Select(c => c.Value).Order(StringComparer.Ordinal),
            authority.RoleNames.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task PlatformRequest_CustomPlatformRole_DropsItsStoredTenantGrants()
    {
        var user = CreateUser("Mixed");

        var principal = await RestoreAsync(user, RequestScopeKind.Platform);

        Assert.Equal([AppPermissions.Audit.View],
            principal.Claims.Where(c => c.Type == AppPermissions.ClaimType).Select(c => c.Value));
    }

    [Theory]
    [InlineData(RequestScopeKind.Public)]
    [InlineData(RequestScopeKind.Account)]
    [InlineData(RequestScopeKind.Workspace)]
    [InlineData(null)]
    public async Task NonPlatformRequests_CarryNoAuthority_EvenForAnOperator(RequestScopeKind? kind)
    {
        var user = CreateUser("Operator");

        var principal = await RestoreAsync(user, kind);

        Assert.DoesNotContain(principal.Claims, c => c.Type is ClaimTypes.Role or AppPermissions.ClaimType);
    }

    [Fact]
    public async Task ResolvePlatform_RoleNameCollision_UsesOnlyTheAssignedRoleId()
    {
        // Unassigned roles that share the assigned role's name, or differ only by case, carry operator authority,
        // a higher rank and more grants. Only the assigned role's id may contribute.
        var user = CreateUser("Viewer");
        SeedRole(PlatformViewerRole.ToUpperInvariant(), scope: RoleScope.Platform, grantsAll: true, rank: 300);
        SeedRole(PlatformViewerRole, [AppPermissions.PlatformRoles.Manage], RoleScope.Platform, 250);

        var authority = await new RoleAuthorityResolver(_dbContext).ResolvePlatformAsync(user.Id);
        var principal = await RestoreAsync(user, RequestScopeKind.Platform);

        Assert.Equal(100, authority.HierarchyRank);
        Assert.Equal([_roles[PlatformViewerRole].Id], authority.RoleIds);
        Assert.Equal(PlatformViewerPermissions,
            principal.Claims.Where(c => c.Type == AppPermissions.ClaimType).Select(c => c.Value));
    }

    #endregion

    #region Escalation guard

    public static TheoryData<string, string[], bool> EscalationCases => new()
    {
        // Named platform grants pass
        { "Operator", [AppPermissions.PlatformRoles.Manage, AppPermissions.Jobs.Manage], true },
        { "PlatformAdmin", [AppPermissions.PlatformUsers.Manage, AppPermissions.PlatformRoles.View], true },
        { "AdminWithJobs", [AppPermissions.PlatformUsers.Manage, AppPermissions.Jobs.Manage], true },
        { "Mixed", [AppPermissions.Audit.View], true },
        { "LegacyAdminPlusViewer", [AppPermissions.PlatformUsers.View], true },
        { "None", [], true },
        // Anything not granted by a held platform role fails, one missing permission is enough
        { "PlatformAdmin", [AppPermissions.PlatformUsers.Manage, AppPermissions.Jobs.View], false },
        { "PlatformAdmin", [AppPermissions.PlatformRoles.Manage], false },
        { "LegacyAdminPlusViewer", [AppPermissions.PlatformUsers.Manage], false },
        { "None", [AppPermissions.PlatformUsers.View], false },
        // Tenant grants never authorize, even through a platform role or for an operator
        { "Operator", [AppPermissions.Users.View], false },
        { "Mixed", [AppPermissions.Users.Manage], false },
        { "LegacyAdmin", [AppPermissions.Users.Manage], false },
        // Historical roles never grant platform permissions, whatever their flags or stored claims
        { "LegacyAdmin", [AppPermissions.PlatformUsers.View], false },
        { "LegacyRoot", [AppPermissions.PlatformUsers.View], false },
        { "LegacyPlatformClaims", [AppPermissions.PlatformUsers.Manage], false },
        { "LegacyPlatformClaims", [AppPermissions.Jobs.View], false },
        // Pins current behaviour: platform authority is expanded by name, so no caller holds the wildcard
        { "Operator", [AppPermissions.Wildcard], false },
        { "LegacyRoot", [AppPermissions.Wildcard], false }
    };

    [Theory]
    [MemberData(nameof(EscalationCases))]
    public async Task EscalationGuard_HoldsOnlyPlatformGrants(string callerSet, string[] required, bool allowed)
    {
        var caller = CreateUser(callerSet);
        var authority = await new RoleAuthorityResolver(_dbContext).ResolvePlatformAsync(caller.Id);

        var result = new PermissionEscalationGuard().EnsureCallerHoldsAll(authority, required,
            ErrorMessages.Roles.CannotGrantUnheldPermission);

        Assert.Equal(allowed, result.IsSuccess);
        if (!allowed)
        {
            Assert.Equal(ErrorMessages.Roles.CannotGrantUnheldPermission, result.Error);
            Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        }
    }

    #endregion

    #region User hierarchy

    public static TheoryData<string, string, string?> HierarchyCases => new()
    {
        // Platform ranks: Operator 300, PlatformAdmin 200, Support 150, Viewer 100, Jobs 0
        { "Operator", "PlatformAdmin", null },
        { "Operator", "Operator", "admin_hierarchy_insufficient" },
        { "PlatformAdmin", "Support", null },
        { "PlatformAdmin", "PlatformAdmin", "admin_hierarchy_insufficient" },
        { "PlatformAdmin", "Operator", "admin_hierarchy_insufficient" },
        { "Support", "Viewer", null },
        { "Jobs", "None", "admin_hierarchy_insufficient" },
        // Outranking is not enough: the action needs platform.users.manage
        { "Viewer", "Jobs", "auth_insufficient_permissions" },
        // Historical roles carry no platform rank, for the caller or the target
        { "LegacyAdmin", "LegacyUser", "admin_hierarchy_insufficient" },
        { "LegacyPlatformClaims", "None", "admin_hierarchy_insufficient" },
        { "LegacyRoot", "None", "admin_hierarchy_insufficient" },
        { "Support", "LegacyAdmin", null },
        { "Support", "LegacyPlatformClaims", null },
        { "PlatformAdmin", "LegacyAdminPlusViewer", null },
        { "Viewer", "LegacyAdminPlusViewer", "admin_hierarchy_insufficient" },
        // Tenant users.manage on top of a platform rank never stands in for the platform grant
        { "LegacyAdminPlusViewer", "Jobs", "auth_insufficient_permissions" }
    };

    [Theory]
    [MemberData(nameof(HierarchyCases))]
    public async Task Hierarchy_UnlockOutcome_UsesPlatformRankAndGrants(string callerSet, string targetSet,
        string? expectedCode)
    {
        var caller = CreateUser(callerSet);
        var target = CreateUser(targetSet);
        _dbContext.Users.Add(target);
        await _dbContext.SaveChangesAsync();

        var result = await CreateAdminService().UnlockUserAsync(caller.Id, target.Id);

        Assert.Equal(expectedCode, result.Error?.Code);
        Assert.Equal(expectedCode is null, result.IsSuccess);
    }

    #endregion

    #region User listing

    [Theory]
    [MemberData(nameof(AllRoleSets))]
    public async Task GetUserById_ListsOnlyPlatformRoles(string roleSet)
    {
        var user = CreateUser(roleSet);

        var output = (await CreateAdminService().GetUserByIdAsync(user.Id)).Value;

        Assert.Equal(Expected[roleSet].Roles.Order(StringComparer.Ordinal), output.Roles.Order(StringComparer.Ordinal));
        Assert.False(output.RequiresOperatorRecovery);
    }

    #endregion

    #region Role catalog

    [Fact]
    public async Task GetRoles_ListsOnlyPlatformRolesWithTheirPlatformGrants()
    {
        var caller = CreateUser("AdminWithJobs");

        var roles = await CreateAdminService().GetRolesAsync(caller.Id);

        Assert.Equal(PlatformCatalog, roles.Select(r => r.Name));
        Assert.All(roles, role => Assert.Equal(RoleScope.Platform, role.Scope));
        Assert.Equal([AppPermissions.Audit.View], roles.Single(r => r.Name == PlatformMixedRole).Permissions);
        Assert.Equal([PlatformAdminRole, PlatformJobsRole],
            roles.Where(r => r.HeldByCaller).Select(r => r.Name).Order(StringComparer.Ordinal));
        Assert.Equal([AppRoles.Superuser, OwnerRole],
            roles.Where(r => r.GrantsAllPermissions).Select(r => r.Name));
    }

    public static TheoryData<string, string, RoleLockReason?> RoleCatalogLockCases => new()
    {
        { "Operator", AppRoles.Superuser, RoleLockReason.RankEqualsCaller },
        { "Operator", PlatformAdminRole, null },
        { "Operator", PlatformJobsRole, null },
        { "Operator", PlatformMixedRole, null },
        // Pins current behaviour: an operator role demands the wildcard, which expanded platform authority never carries
        { "Operator", OwnerRole, RoleLockReason.PermissionsNotHeld },
        { "PlatformAdmin", AppRoles.Superuser, RoleLockReason.RankAboveCaller },
        { "PlatformAdmin", PlatformAdminRole, RoleLockReason.RankEqualsCaller },
        { "PlatformAdmin", PlatformViewerRole, RoleLockReason.RolesManageNotHeld },
        { "PlatformAdmin", PlatformJobsRole, RoleLockReason.PermissionsNotHeld },
        { "PlatformAdmin", PlatformMixedRole, RoleLockReason.PermissionsNotHeld },
        { "LegacyAdmin", PlatformViewerRole, RoleLockReason.RankAboveCaller },
        { "LegacyAdmin", PlatformJobsRole, RoleLockReason.RankEqualsCaller },
        { "LegacyPlatformClaims", PlatformAdminRole, RoleLockReason.RankAboveCaller }
    };

    [Theory]
    [MemberData(nameof(RoleCatalogLockCases))]
    public async Task GetRoles_LockReason_UsesPlatformAuthority(string callerSet, string roleName,
        RoleLockReason? expected)
    {
        var caller = CreateUser(callerSet);

        var role = (await CreateAdminService().GetRolesAsync(caller.Id)).Single(r => r.Name == roleName);

        Assert.Equal(expected, role.LockReason);
        Assert.Equal(expected is null, role.CanManage);
        Assert.DoesNotContain(AppPermissions.Wildcard, role.MissingPermissions);
    }

    #endregion

    #region User role assignment

    public static TheoryData<string, string, string, bool, RoleAssignmentLockReason?> AssignCases => new()
    {
        { "Operator", "Viewer", PlatformSupportRole, true, null },
        { "Operator", Self, PlatformViewerRole, true, RoleAssignmentLockReason.SelfAssignment },
        { "Operator", "Viewer", AppRoles.Superuser, true, RoleAssignmentLockReason.RankEqualsCaller },
        // Pins current behaviour: even an operator cannot hand out an operator role, which demands the wildcard
        { "Operator", "Viewer", OwnerRole, true, RoleAssignmentLockReason.PermissionsNotHeld },
        { "PlatformAdmin", "Viewer", PlatformSupportRole, true, null },
        { "PlatformAdmin", "Viewer", PlatformSupportRole, false, RoleAssignmentLockReason.EmailNotVerified },
        { "PlatformAdmin", "Viewer", PlatformAdminRole, true, RoleAssignmentLockReason.RankEqualsCaller },
        { "PlatformAdmin", "Viewer", AppRoles.Superuser, true, RoleAssignmentLockReason.RankAboveCaller },
        { "PlatformAdmin", "Viewer", PlatformJobsRole, true, RoleAssignmentLockReason.PermissionsNotHeld },
        { "PlatformAdmin", "Viewer", PlatformMixedRole, true, RoleAssignmentLockReason.PermissionsNotHeld },
        { "AdminWithJobs", "Viewer", PlatformJobsRole, false, null },
        { "Support", "PlatformAdmin", PlatformViewerRole, true, RoleAssignmentLockReason.TargetNotOutranked },
        // A historical role on the target adds no rank
        { "Support", "LegacyAdmin", PlatformViewerRole, true, null },
        { "Support", "LegacyPlatformClaims", PlatformViewerRole, true, null },
        { "Support", "LegacyAdminPlusViewer", PlatformSupportRole, true, RoleAssignmentLockReason.RankEqualsCaller }
    };

    [Theory]
    [MemberData(nameof(AssignCases))]
    public async Task AssignRole_ReportedLockAndMutationOutcome_MatchBaseline(string callerSet, string targetSet,
        string roleName, bool targetEmailConfirmed, RoleAssignmentLockReason? expected)
    {
        var (caller, target) = CreateCallerAndTarget(callerSet, targetSet);
        target.EmailConfirmed = targetEmailConfirmed;
        _userManager.UpdateAsync(Arg.Any<ApplicationUser>()).Returns(_ => DiscardRoleRowChanges());
        var sut = CreateAdminService();

        var view = (await sut.GetUserRoleAssignmentAsync(caller.Id, target.Id)).Value;
        var role = view.AssignableRoles.Single(r => r.Name == roleName);

        Assert.Equal(expected, role.LockReason);
        await AssertAssignMatchesAsync(sut, caller.Id, target.Id, role, $"{callerSet} -> {targetSet}, {roleName}");
    }

    public static TheoryData<string, string, string, RoleAssignmentLockReason?> RemoveCases => new()
    {
        { "Operator", "PlatformAdmin", PlatformAdminRole, null },
        { "Operator", "AdminWithJobs", PlatformJobsRole, null },
        { "PlatformAdmin", "Support", PlatformSupportRole, null },
        { "Support", "Viewer", PlatformViewerRole, null },
        { "PlatformAdmin", Self, PlatformAdminRole, RoleAssignmentLockReason.SelfAssignment },
        { "PlatformAdmin", "AdminWithJobs", PlatformJobsRole, RoleAssignmentLockReason.TargetNotOutranked },
        { "PlatformAdmin", "Operator", AppRoles.Superuser, RoleAssignmentLockReason.TargetNotOutranked },
        // The target's historical Admin role adds no rank
        { "Support", "LegacyAdminPlusViewer", PlatformViewerRole, null }
    };

    [Theory]
    [MemberData(nameof(RemoveCases))]
    public async Task RemoveRole_ReportedLockAndMutationOutcome_MatchBaseline(string callerSet, string targetSet,
        string roleName, RoleAssignmentLockReason? expected)
    {
        var (caller, target) = CreateCallerAndTarget(callerSet, targetSet);
        _userManager.UpdateAsync(Arg.Any<ApplicationUser>()).Returns(_ => DiscardRoleRowChanges());
        var sut = CreateAdminService();

        var view = (await sut.GetUserRoleAssignmentAsync(caller.Id, target.Id)).Value;
        var role = view.CurrentRoles.Single(r => r.Name == roleName);

        Assert.Equal(expected, role.LockReason);
        await AssertRemoveMatchesAsync(sut, caller.Id, target.Id, role, $"{callerSet} -> {targetSet}, {roleName}");
    }

    /// <summary>Callers of the full matrix: holders of the platform assign grant at every rank, and non-holders.</summary>
    private static readonly string[] MatrixCallers =
        ["Operator", "PlatformAdmin", "AdminWithJobs", "Support", "Viewer", "LegacyAdmin", "LegacyAdminPlusViewer", "None"];

    /// <summary>Targets of the full matrix; <c>Self</c> is the caller.</summary>
    private static readonly string[] MatrixTargets =
        [Self, "Viewer", "Jobs", "Support", "PlatformAdmin", "Operator", "LegacyAdmin", "LegacyAdminPlusViewer", "None"];

    public static TheoryData<string, string> MatrixPairs()
    {
        var data = new TheoryData<string, string>();
        foreach (var caller in MatrixCallers)
        {
            foreach (var target in MatrixTargets)
            {
                data.Add(caller, target);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(MatrixPairs))]
    public async Task RoleAssignmentReadModel_ListsPlatformRolesAndEveryReportedFlagMatchesTheMutations(
        string callerSet, string targetSet)
    {
        var (caller, target) = CreateCallerAndTarget(callerSet, targetSet);
        target.EmailConfirmed = true;
        _userManager.UpdateAsync(Arg.Any<ApplicationUser>()).Returns(_ => DiscardRoleRowChanges());
        var sut = CreateAdminService();
        var effectiveTarget = targetSet == Self ? callerSet : targetSet;
        var holdsAssignRoles = AssignRolesHolders.Contains(callerSet);

        var view = (await sut.GetUserRoleAssignmentAsync(caller.Id, target.Id)).Value;

        Assert.Equal(Expected[callerSet].Rank, view.CallerRank);
        Assert.Equal(Expected[effectiveTarget].Rank, view.TargetRank);
        Assert.Equal(Expected[effectiveTarget].Roles.Order(StringComparer.Ordinal),
            view.CurrentRoles.Select(r => r.Name).Order(StringComparer.Ordinal));
        Assert.Equal(holdsAssignRoles ? PlatformCatalog.Except(Expected[effectiveTarget].Roles) : [],
            view.AssignableRoles.Select(r => r.Name));
        Assert.DoesNotContain(view.AssignableRoles, r => r.Name is OwnerRole or AppRoles.Superuser && r.CanAssign);

        foreach (var role in view.AssignableRoles)
        {
            await AssertAssignMatchesAsync(sut, caller.Id, target.Id, role, $"{callerSet} -> {targetSet}, {role.Name}");
        }

        foreach (var role in view.CurrentRoles)
        {
            var context = $"{callerSet} -> {targetSet}, {role.Name}";
            if (!holdsAssignRoles)
            {
                // An endpoint-level lock: the removal endpoint refuses the caller (AdminControllerTests)
                Assert.Equal(RoleAssignmentLockReason.AssignRolesNotHeld, role.LockReason);
                continue;
            }

            await AssertRemoveMatchesAsync(sut, caller.Id, target.Id, role, context);
        }
    }

    public static TheoryData<string> LegacyRoleCases() => [.. LegacyRoles];

    [Theory]
    [MemberData(nameof(LegacyRoleCases))]
    public async Task HistoricalRole_IsNeitherListedNorAssignableNorRemovable(string roleName)
    {
        var caller = CreateUser("Operator");
        var holder = CreateUser("Viewer");
        var other = CreateUser("Viewer");
        var legacy = _roles[roleName];
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = holder.Id, RoleId = legacy.Id });
        await _dbContext.SaveChangesAsync();
        // A save that slips past the refusal would persist, and the row checks below would catch it
        _userManager.UpdateAsync(Arg.Any<ApplicationUser>()).Returns(_ =>
        {
            _dbContext.SaveChanges();
            return IdentityResult.Success;
        });
        var sut = CreateAdminService();

        var view = (await sut.GetUserRoleAssignmentAsync(caller.Id, holder.Id)).Value;
        var assign = await sut.AssignRoleAsync(caller.Id, other.Id, new AssignRoleInput(roleName));
        var assignById = await sut.AssignRoleByIdAsync(caller.Id, other.Id, legacy.Id);
        var remove = await sut.RemoveRoleAsync(caller.Id, holder.Id, roleName);
        var removeById = await sut.RemoveRoleByIdAsync(caller.Id, holder.Id, legacy.Id);

        Assert.Equal([PlatformViewerRole], view.CurrentRoles.Select(r => r.Name));
        Assert.DoesNotContain(view.AssignableRoles, r => r.Id == legacy.Id);
        Assert.Equal(100, view.TargetRank);
        Assert.Equal(ErrorMessages.Admin.RoleNotFound, assign.Error);
        Assert.Equal((ErrorMessages.Admin.RoleNotFound, ErrorType.NotFound), (assignById.Error, assignById.ErrorType));
        Assert.Equal(ErrorMessages.Admin.RoleNotFound, remove.Error);
        Assert.Equal((ErrorMessages.Admin.RoleNotFound, ErrorType.NotFound), (removeById.Error, removeById.ErrorType));
        Assert.True(await _dbContext.UserRoles.AnyAsync(ur => ur.UserId == holder.Id && ur.RoleId == legacy.Id));
        Assert.False(await _dbContext.UserRoles.AnyAsync(ur => ur.UserId == other.Id && ur.RoleId == legacy.Id));
    }

    /// <summary>
    /// Runs the assignment by name and by id and checks both reach the outcome the read model reported.
    /// </summary>
    private static async Task AssertAssignMatchesAsync(AdminService sut, Guid callerId, Guid targetId,
        AssignableRoleOutput role, string context)
    {
        var result = await sut.AssignRoleAsync(callerId, targetId, new AssignRoleInput(role.Name));
        var byId = await sut.AssignRoleByIdAsync(callerId, targetId, role.Id);
        context = $"{context}: {role.LockReason}";

        Assert.True((result.Error, result.ErrorType) == (byId.Error, byId.ErrorType),
            $"{context} by id was {byId.Error?.Code}, by name {result.Error?.Code}");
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

    /// <summary>
    /// Runs the removal by name and by id and checks both reach the outcome the read model reported.
    /// </summary>
    private static async Task AssertRemoveMatchesAsync(AdminService sut, Guid callerId, Guid targetId,
        AssignedRoleOutput role, string context)
    {
        var result = await sut.RemoveRoleAsync(callerId, targetId, role.Name);
        var byId = await sut.RemoveRoleByIdAsync(callerId, targetId, role.Id);
        context = $"{context}: {role.LockReason}";

        Assert.True((result.Error, result.ErrorType) == (byId.Error, byId.ErrorType),
            $"{context} by id was {byId.Error?.Code}, by name {result.Error?.Code}");
        Assert.Equal(role.CanRemove, role.LockReason is null);
        switch (role.LockReason)
        {
            case null:
                // The only held operator role sits at the top rank, so the last-operator guard is never reached here
                Assert.True(result.IsSuccess, $"{context} was refused with {result.Error?.Code}");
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

    private (ApplicationUser Caller, ApplicationUser Target) CreateCallerAndTarget(string callerSet, string targetSet)
    {
        var caller = CreateUser(callerSet);
        return (caller, targetSet == Self ? caller : CreateUser(targetSet));
    }

    #endregion

    #region Fixture

    private ApplicationRole SeedRole(string name, string[]? permissions = null, RoleScope? scope = null,
        int? rank = null, bool grantsAll = false)
    {
        var role = TestRoles.Create(name);
        if (rank is { } explicitRank)
        {
            role.Rank = explicitRank;
        }

        if (scope is { } explicitScope)
        {
            role.Scope = explicitScope;
        }

        if (grantsAll)
        {
            role.GrantsAllPermissions = true;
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
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = $"{roleSet.ToLowerInvariant()}-{Guid.NewGuid():N}@test.com",
            SecurityStamp = "stamp"
        };

        foreach (var name in RoleSets[roleSet])
        {
            _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = user.Id, RoleId = _roles[name].Id });
        }

        _dbContext.SaveChanges();
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        return user;
    }

    /// <summary>
    /// Restores the request principal of a validated token for an endpoint of the given scope (none when null).
    /// The incoming principal also carries stale role and permission claims, which must never survive.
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
            new Claim(AppPermissions.ClaimType, AppPermissions.PlatformRoles.Manage),
            new Claim(AppPermissions.ClaimType, AppPermissions.Users.Manage)
        ], "Bearer"));

        return await RequestAuthority.RestoreAsync(context, validated, user.Id, "security_stamp");
    }

    private RoleManager<ApplicationRole> CreateRoleManager() => new(
        new RoleStore<ApplicationRole, MyProjectDbContext, Guid>(_dbContext),
        [new RoleValidator<ApplicationRole>()],
        new UpperInvariantLookupNormalizer(),
        new IdentityErrorDescriber(),
        NullLogger<RoleManager<ApplicationRole>>.Instance);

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
            new RoleAuthorityResolver(_dbContext),
            new PlatformOperatorGuard(_dbContext), Substitute.For<IFileStorageService>(), _authOptions,
            Options.Create(new EmailOptions { FrontendBaseUrl = "https://example.com" }),
            Substitute.For<ILogger<AdminService>>());

    #endregion
}
