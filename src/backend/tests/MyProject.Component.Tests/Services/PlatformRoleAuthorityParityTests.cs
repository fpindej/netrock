using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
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
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Parity between what the platform role read models report and what the role mutations accept,
/// over real Identity role storage: for every caller and every role, the role detail's lock reason
/// matches the outcome of a mutation that reaches the authority rule, the role list reports the same
/// flags as the detail, every grantable permission is accepted by set-permissions and nothing else
/// is, and every reported rank range is exactly what create and update accept.
/// <para>
/// The roles are platform roles (the operator, custom roles at several ranks, a custom operator-shaped
/// role and a platform role storing inert tenant claims) next to legacy tenant-scope roles (the
/// built-in Admin and User and a grants-all tenant role) holding the tenant grants that once managed
/// roles. Legacy roles are never listed, readable or mutable, and holding one lends no authority.
/// </para>
/// </summary>
public class PlatformRoleAuthorityParityTests : IDisposable
{
    private const string Director = "Director";
    private const string Steward = "Steward";
    private const string Member = "Member";
    private const string Auditor = "Auditor";
    private const string OperatorShaped = "Operator";
    private const string Mixed = "Mixed";
    private const string LegacyRoot = "LegacyRoot";

    private static readonly string[] DirectorPermissions =
    [
        AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage,
        AppPermissions.PlatformUsers.AssignRoles, AppPermissions.PlatformRoles.View
    ];

    private static readonly string[] StewardPermissions =
    [
        AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage,
        AppPermissions.PlatformRoles.View, AppPermissions.PlatformRoles.Manage
    ];

    private static readonly string[] LegacyAdminPermissions =
    [
        AppPermissions.Users.View, AppPermissions.Roles.View, AppPermissions.Roles.Manage
    ];

    private readonly MyProjectDbContext _dbContext = TestDbContextFactory.Create();
    private readonly Dictionary<string, ApplicationRole> _roles = [];

    public PlatformRoleAuthorityParityTests()
    {
        SeedRole(AppRoles.Superuser);
        SeedRole(Director, DirectorPermissions, rank: 200);
        SeedRole(Steward, StewardPermissions, rank: 150);
        SeedRole(Member, rank: 100);
        SeedRole(Auditor, [AppPermissions.PlatformUsers.ViewPii, AppPermissions.PlatformUsers.View]);
        SeedRole(OperatorShaped, grantsAll: true);
        SeedRole(Mixed, [AppPermissions.PlatformUsers.View, AppPermissions.Users.View, AppPermissions.Roles.Manage]);

        // Legacy tenant-scope data
        SeedRole(AppRoles.Admin, LegacyAdminPermissions, scope: RoleScope.Tenant);
        SeedRole(AppRoles.User, scope: RoleScope.Tenant);
        SeedRole(LegacyRoot, [AppPermissions.Users.View], grantsAll: true, scope: RoleScope.Tenant);
    }

    public void Dispose() => _dbContext.Dispose();

    /// <summary>The callers, keyed by a readable label: the roles each one holds.</summary>
    private static readonly Dictionary<string, string[]> Callers = new()
    {
        ["Superuser"] = [AppRoles.Superuser],
        ["Director"] = [Director],
        ["Steward"] = [Steward],
        ["DirectorSteward"] = [Director, Steward],
        ["Auditor"] = [Auditor],
        ["Mixed"] = [Mixed],
        ["LegacyAdmin"] = [AppRoles.Admin],
        ["LegacyAdminSteward"] = [AppRoles.Admin, Steward],
        ["None"] = []
    };

    private static readonly string[] PlatformRoleNames =
        [AppRoles.Superuser, Director, Steward, Member, Auditor, OperatorShaped, Mixed];

    private static readonly string[] LegacyRoleNames = [AppRoles.Admin, AppRoles.User, LegacyRoot];

    public static TheoryData<string, string> Pairs()
    {
        var data = new TheoryData<string, string>();
        foreach (var caller in Callers.Keys)
        {
            foreach (var role in PlatformRoleNames.Concat(LegacyRoleNames))
            {
                data.Add(caller, role);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public async Task RoleDetail_LockReasonMatchesTheMutationOutcome(string callerSet, string roleName)
    {
        var callerId = AddCaller(callerSet);
        var role = _roles[roleName];
        var service = CreateService();

        // Every mutation refuses a caller without platform.roles.manage before it reads the role
        var holdsRolesManage = (await new RoleAuthorityResolver(_dbContext).ResolvePlatformAsync(callerId))
            .Permissions.Contains(AppPermissions.PlatformRoles.Manage);
        var read = await service.GetRoleDetailAsync(role.Id, callerId);
        if (role.Scope != RoleScope.Platform)
        {
            var (error, errorType) = holdsRolesManage
                ? (ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound)
                : (ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden);
            AssertRefused(read, ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound);
            AssertRefused(await service.UpdateRoleAsync(role.Id, new UpdateRoleInput(null, "Probe", null), callerId),
                error, errorType);
            AssertRefused(await service.DeleteRoleAsync(role.Id, callerId), error, errorType);
            return;
        }

        var detail = read.Value;
        Assert.Equal(detail.CanManage, detail.LockReason is null);
        Assert.DoesNotContain(AppPermissions.Wildcard, detail.MissingPermissions);
        Assert.All(detail.Permissions.Concat(detail.MissingPermissions).Concat(detail.GrantablePermissions),
            permission => Assert.Contains(permission, AppPermissions.Platform));

        var probe = await ProbeAuthorityAsync(service, detail, callerId);
        if (!holdsRolesManage)
        {
            // Read flags still name the first rule that locks the role; the mutation refuses at the caller gate
            Assert.False(detail.CanManage);
            Assert.False(detail.CanEditDescription);
            if (probe is not null)
            {
                AssertRefused(probe, ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden);
            }

            return;
        }

        if (probe is null)
        {
            // Only a held operator system role has no mutation that reaches the rule, and nobody outranks its holder
            Assert.Equal(RoleLockReason.RankEqualsCaller, detail.LockReason);
            return;
        }

        switch (detail.LockReason)
        {
            case null:
                Assert.True(probe.IsSuccess, probe.Error?.Code);
                break;
            case RoleLockReason.RankAboveCaller or RoleLockReason.RankEqualsCaller:
                AssertRefused(probe, ErrorMessages.Roles.RankInsufficient, ErrorType.Validation);
                break;
            case RoleLockReason.PermissionsNotHeld:
                AssertRefused(probe, ErrorMessages.Roles.TargetPermissionsUnheld, ErrorType.Forbidden);
                break;
            default:
                Assert.Fail($"Unexpected lock reason {detail.LockReason}");
                break;
        }
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public async Task RoleList_ReportsWhatTheDetailReports_AndNoLegacyRole(string callerSet, string roleName)
    {
        var callerId = AddCaller(callerSet);
        var role = _roles[roleName];

        var listed = (await CreateAdminService().GetRolesAsync(callerId)).SingleOrDefault(r => r.Id == role.Id);
        if (role.Scope != RoleScope.Platform)
        {
            Assert.Null(listed);
            return;
        }

        var detail = (await CreateService().GetRoleDetailAsync(role.Id, callerId)).Value;
        Assert.NotNull(listed);
        Assert.Equal((detail.CanManage, detail.CanEditDescription, detail.HeldByCaller, detail.LockReason),
            (listed.CanManage, listed.CanEditDescription, listed.HeldByCaller, listed.LockReason));
        Assert.Equal(detail.MissingPermissions, listed.MissingPermissions);
        Assert.Equal(detail.Permissions, listed.Permissions);
    }

    public static TheoryData<string, string> GrantableCases => new()
    {
        { "Superuser", Auditor },
        { "Superuser", Director },
        { "Superuser", Mixed },
        { "Steward", Member },
        { "DirectorSteward", Mixed },
        { "LegacyAdminSteward", Mixed }
    };

    [Theory]
    [MemberData(nameof(GrantableCases))]
    public async Task GrantablePermissions_MatchWhatSetPermissionsAccepts(string callerSet, string roleName)
    {
        var callerId = AddCaller(callerSet);
        var role = _roles[roleName];
        var service = CreateService();
        var detail = (await service.GetRoleDetailAsync(role.Id, callerId)).Value;
        Assert.True(detail.CanManage);

        foreach (var permission in AppPermissions.All)
        {
            var result = await service.SetRolePermissionsAsync(role.Id,
                new SetRolePermissionsInput([.. detail.Permissions, permission]), callerId);

            if (detail.GrantablePermissions.Contains(permission))
            {
                Assert.True(result.IsSuccess, $"{permission} is grantable but was refused: {result.Error?.Code}");
            }
            else if (AppPermissions.Platform.Contains(permission))
            {
                Assert.Equal(ErrorMessages.Roles.CannotGrantUnheldPermission, result.Error);
            }
            else
            {
                Assert.Equal(ErrorMessages.Roles.InvalidPermission, result.Error);
            }
        }
    }

    [Theory]
    [InlineData("Superuser")]
    [InlineData("DirectorSteward")]
    public async Task OperatorShapedRole_IsNeverManageable_AndItsPermissionsAreFixed(string callerSet)
    {
        // Fail closed: an operator role requires the wildcard, which no caller resolved by name holds
        var callerId = AddCaller(callerSet);
        var role = _roles[OperatorShaped];
        var service = CreateService();

        var detail = (await service.GetRoleDetailAsync(role.Id, callerId)).Value;
        var result = await service.SetRolePermissionsAsync(role.Id,
            new SetRolePermissionsInput([AppPermissions.PlatformUsers.View]), callerId);

        Assert.False(detail.CanManage);
        Assert.Equal(RoleLockReason.PermissionsNotHeld, detail.LockReason);
        Assert.Empty(detail.MissingPermissions);
        Assert.Empty(detail.GrantablePermissions);
        Assert.Equal(ErrorMessages.Roles.PlatformOperatorPermissionsFixed, result.Error);
        AssertRefused(await service.DeleteRoleAsync(role.Id, callerId),
            ErrorMessages.Roles.TargetPermissionsUnheld, ErrorType.Forbidden);
    }

    public static TheoryData<string, string> RankRangeCases => new()
    {
        // Below the ceiling the caller's rank bounds the range; at the ceiling the custom range wins
        { "Superuser", "roles_rank_out_of_range" },
        { "DirectorSteward", "roles_rank_insufficient" },
        { "Steward", "roles_rank_insufficient" },
        { "LegacyAdminSteward", "roles_rank_insufficient" }
    };

    [Theory]
    [MemberData(nameof(RankRangeCases))]
    public async Task RankRange_MaxIsAcceptedAndOneMoreIsRefused(string callerSet, string refusalCode)
    {
        var callerId = AddCaller(callerSet);
        var role = SeedRole("Probe");
        var service = CreateService();

        var range = (await service.GetRoleDetailAsync(role.Id, callerId)).Value.RankRange;
        Assert.NotNull(range);

        var above = await service.UpdateRoleAsync(role.Id, new UpdateRoleInput(null, null, range.Max + 1), callerId);
        var atMax = await service.UpdateRoleAsync(role.Id, new UpdateRoleInput(null, null, range.Max), callerId);

        Assert.Equal(refusalCode, above.Error?.Code);
        Assert.True(atMax.IsSuccess);
    }

    public static TheoryData<string, int?, string> NewRoleRankRangeCases => new()
    {
        { "Superuser", 299, "roles_rank_out_of_range" },
        { "DirectorSteward", 199, "roles_rank_insufficient" },
        { "Steward", 149, "roles_rank_insufficient" },
        // The legacy Admin's rank 200 counts for nothing: only the platform Steward rank does
        { "LegacyAdminSteward", 149, "roles_rank_insufficient" },
        // Rank 0 and no platform.roles.manage: no range, and not even a rank-0 role can be created
        { "LegacyAdmin", null, "auth_insufficient_permissions" },
        { "Auditor", null, "auth_insufficient_permissions" },
        { "None", null, "auth_insufficient_permissions" }
    };

    [Theory]
    [MemberData(nameof(NewRoleRankRangeCases))]
    public async Task NewRoleRankRange_MaxIsAcceptedAndOneMoreIsRefused(string callerSet, int? expectedMax,
        string refusalCode)
    {
        var callerId = AddCaller(callerSet);
        var service = CreateService();

        var range = (await service.GetCallerAuthorityAsync(callerId)).NewRoleRankRange;
        Assert.Equal(expectedMax, range?.Max);
        var max = range?.Max ?? 0;

        var above = await service.CreateRoleAsync(new CreateRoleInput("Above", null, max + 1), callerId);
        var atMax = await service.CreateRoleAsync(new CreateRoleInput("AtMax", null, max), callerId);

        Assert.Equal(refusalCode, above.Error?.Code);
        if (refusalCode == ErrorMessages.Auth.InsufficientPermissions.Code)
        {
            // The caller gate refuses every create of a caller without platform.roles.manage
            Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, atMax.Error);
            Assert.False(_dbContext.Roles.Any(r => r.Name == "AtMax"));
            return;
        }

        Assert.True(atMax.IsSuccess);
        Assert.Equal(RoleScope.Platform, _dbContext.Roles.Single(r => r.Id == atMax.Value).Scope);
    }

    public static TheoryData<string> FirstRoleCallers => new() { "Superuser", "LegacyAdmin", "None" };

    /// <summary>
    /// The first custom role of an install: only the operator role and legacy tenant data exist
    /// besides it. The list, detail and placements agree with each other and with the mutations, and
    /// an operator caller can place it at a positive rank below the operator role, never at or over
    /// the ceiling.
    /// </summary>
    [Theory]
    [MemberData(nameof(FirstRoleCallers))]
    public async Task FirstCustomRole_UnderOnlySuperuser_ReadModelsMatchTheMutations(string callerSet)
    {
        RemovePlatformRolesExcept(AppRoles.Superuser);
        var callerId = AddCaller(callerSet);
        var first = SeedRole("First");
        var superuserId = _roles[AppRoles.Superuser].Id;
        var service = CreateService();

        var detail = (await service.GetRoleDetailAsync(first.Id, callerId)).Value;
        var options = (await service.GetRolePlacementsAsync(first.Id, callerId)).Value.Options;

        if (callerSet != "Superuser")
        {
            Assert.False(detail.CanManage);
            Assert.Null(detail.RankRange);
            Assert.Empty(detail.GrantablePermissions);
            Assert.All(options, o => Assert.False(o.CanPlace));
            Assert.True((await service.SetRolePositionAsync(first.Id,
                new SetRolePositionInput(superuserId, RolePlacement.Below), callerId)).IsFailure);
            Assert.Equal(0, StoredRank(first.Id));
            await AssertListedAsDetailedAsync(first.Id, callerId, detail);
            return;
        }

        // Every place the read model offers is a move the endpoint makes, inside the detail's range
        var range = detail.RankRange;
        Assert.NotNull(range);
        Assert.Equal((0, RoleRankRules.TenantRankCeiling - 1), (range.Min, range.Max));
        Assert.Contains(options, o => o is { Placement: RolePlacement.Below, CanPlace: true }
                                      && o.AnchorRoleId == superuserId);
        foreach (var option in options.Where(o => o.Placement != RolePlacement.NoAuthority))
        {
            ResetRank(first.Id);
            var moved = await service.SetRolePositionAsync(first.Id,
                new SetRolePositionInput(option.AnchorRoleId, option.Placement), callerId);

            Assert.Equal(option.CanPlace, moved.IsSuccess);
            if (moved.IsSuccess)
            {
                Assert.InRange(moved.Value.Rank, 1, range.Max);
                Assert.Equal(moved.Value.Rank, StoredRank(first.Id));
            }
            else
            {
                Assert.Equal(ErrorMessages.Roles.RankOutOfRange, moved.Error);
                Assert.Equal(0, StoredRank(first.Id));
            }
        }

        Assert.Equal(RoleRankRules.TenantRankCeiling, StoredRank(superuserId));

        // The range and the grantable permissions are exactly what update and set-permissions accept
        ResetRank(first.Id);
        Assert.Equal(ErrorMessages.Roles.RankOutOfRange, (await service.UpdateRoleAsync(first.Id,
            new UpdateRoleInput(null, null, range.Max + 1), callerId)).Error);
        Assert.True((await service.UpdateRoleAsync(first.Id,
            new UpdateRoleInput(null, null, range.Max), callerId)).IsSuccess);
        Assert.Equal(AppPermissions.Platform, detail.GrantablePermissions);
        Assert.Equal(ErrorMessages.Roles.InvalidPermission, (await service.SetRolePermissionsAsync(first.Id,
            new SetRolePermissionsInput([AppPermissions.Roles.Manage]), callerId)).Error);
        Assert.True((await service.SetRolePermissionsAsync(first.Id,
            new SetRolePermissionsInput(detail.GrantablePermissions), callerId)).IsSuccess);
        await AssertListedAsDetailedAsync(first.Id, callerId, detail);
    }

    /// <summary>Asserts the role list reports the same authority flags as the role detail.</summary>
    private async Task AssertListedAsDetailedAsync(Guid roleId, Guid callerId, RoleDetailOutput detail)
    {
        var listed = (await CreateAdminService().GetRolesAsync(callerId)).Single(r => r.Id == roleId);
        Assert.Equal((detail.CanManage, detail.CanEditDescription, detail.HeldByCaller, detail.LockReason),
            (listed.CanManage, listed.CanEditDescription, listed.HeldByCaller, listed.LockReason));
    }

    /// <summary>
    /// Runs the role mutation that reaches the role authority rule with nothing else in the way:
    /// a rename for a custom role (never exempt), a description edit for an unheld system role, and
    /// saving back the current permissions of a held system role. A held operator system role has
    /// none (its rename, rank and permissions are fixed and its description is exempt).
    /// </summary>
    private static async Task<Result?> ProbeAuthorityAsync(RoleManagementService service, RoleDetailOutput detail,
        Guid callerId)
    {
        if (!detail.IsSystem)
        {
            return await service.UpdateRoleAsync(detail.Id, new UpdateRoleInput($"{detail.Name}Renamed", null, null),
                callerId);
        }

        if (!detail.HeldByCaller)
        {
            return await service.UpdateRoleAsync(detail.Id, new UpdateRoleInput(null, "Probe", null), callerId);
        }

        if (!detail.GrantsAllPermissions)
        {
            return await service.SetRolePermissionsAsync(detail.Id, new SetRolePermissionsInput(detail.Permissions),
                callerId);
        }

        return null;
    }

    /// <summary>The permissions a caller's roles grant on a platform request: none from a tenant-scope role.</summary>
    private IEnumerable<string> PlatformPermissionsOf(string callerSet)
        => Callers[callerSet]
            .Select(name => _roles[name])
            .Where(role => role.Scope == RoleScope.Platform)
            .SelectMany(role => _dbContext.RoleClaims.Where(c => c.RoleId == role.Id).Select(c => c.ClaimValue ?? ""))
            .ToList();

    private static void AssertRefused(Result result, Error error, ErrorType errorType)
    {
        Assert.True(result.IsFailure);
        Assert.Equal(error, result.Error);
        Assert.Equal(errorType, result.ErrorType);
    }

    private static void AssertRefused<T>(Result<T> result, Error error, ErrorType errorType)
    {
        Assert.True(result.IsFailure);
        Assert.Equal(error, result.Error);
        Assert.Equal(errorType, result.ErrorType);
    }

    /// <summary>
    /// Adds a role: a built-in name keeps its definition unless <paramref name="scope"/> overrides it,
    /// any other name is a custom platform role unless <paramref name="scope"/> says otherwise.
    /// </summary>
    private ApplicationRole SeedRole(string name, string[]? permissions = null, bool grantsAll = false,
        RoleScope? scope = null, int? rank = null)
    {
        var role = TestRoles.Create(name);
        role.Rank = rank ?? role.Rank;
        role.GrantsAllPermissions = grantsAll || role.GrantsAllPermissions;
        role.Scope = scope ?? (role.IsSystem ? role.Scope : RoleScope.Platform);
        _dbContext.Roles.Add(role);
        _dbContext.RoleClaims.AddRange((permissions ?? []).Select(permission => new IdentityRoleClaim<Guid>
        {
            RoleId = role.Id,
            ClaimType = AppPermissions.ClaimType,
            ClaimValue = permission
        }));
        _dbContext.SaveChanges();
        _dbContext.ChangeTracker.Clear();
        _roles[name] = role;
        return role;
    }

    /// <summary>Deletes every seeded platform role but <paramref name="kept"/>; legacy tenant roles stay.</summary>
    private void RemovePlatformRolesExcept(string kept)
    {
        var removed = _roles.Values.Where(r => r.Scope == RoleScope.Platform && r.Name != kept).ToList();
        _dbContext.Roles.RemoveRange(_dbContext.Roles.Where(r => removed.Select(x => x.Id).Contains(r.Id)));
        _dbContext.SaveChanges();
        _dbContext.ChangeTracker.Clear();
        foreach (var role in removed)
        {
            _roles.Remove(role.Name!);
        }
    }

    private int StoredRank(Guid roleId) => _dbContext.Roles.AsNoTracking().Single(r => r.Id == roleId).Rank;

    /// <summary>Puts the role back at rank 0 with a fresh stamp, as a fresh request would find it.</summary>
    private void ResetRank(Guid roleId)
    {
        var role = _dbContext.Roles.Single(r => r.Id == roleId);
        role.Rank = 0;
        role.ConcurrencyStamp = Guid.NewGuid().ToString();
        _dbContext.SaveChanges();
        _dbContext.ChangeTracker.Clear();
    }

    private Guid AddCaller(string callerSet)
    {
        var id = Guid.NewGuid();
        _dbContext.Users.Add(new ApplicationUser
        {
            Id = id,
            UserName = $"{id:N}@test.com",
            SecurityStamp = Guid.NewGuid().ToString(),
            EmailConfirmed = true
        });
        _dbContext.UserRoles.AddRange(Callers[callerSet].Select(name =>
            new IdentityUserRole<Guid> { UserId = id, RoleId = _roles[name].Id }));
        _dbContext.SaveChanges();
        _dbContext.ChangeTracker.Clear();
        return id;
    }

    private RoleManager<ApplicationRole> CreateRoleManager() => new(
        new RoleStore<ApplicationRole, MyProjectDbContext, Guid>(_dbContext),
        [new RoleValidator<ApplicationRole>()], new UpperInvariantLookupNormalizer(),
        new IdentityErrorDescriber(), NullLogger<RoleManager<ApplicationRole>>.Instance);

    private RoleManagementService CreateService() =>
        new(CreateRoleManager(), _dbContext, Substitute.For<HybridCache>(), Substitute.For<IAuditService>(),
            new PermissionEscalationGuard(),
            new RoleAuthorityResolver(_dbContext), TimeProvider.System, Substitute.For<ILogger<RoleManagementService>>());

    private AdminService CreateAdminService()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
        var authOptions = Options.Create(new AuthenticationOptions
        {
            Jwt = new AuthenticationOptions.JwtOptions
            {
                Key = "ThisIsATestSigningKeyThatIsAtLeast64CharactersLongForTestFixtures!",
                Issuer = "test-issuer",
                Audience = "test-audience"
            }
        });

        return new AdminService(
            IdentityMockHelpers.CreateMockUserManager(), CreateRoleManager(), _dbContext,
            Substitute.For<HybridCache>(), timeProvider, Substitute.For<ITemplatedEmailSender>(),
            new EmailTokenService(_dbContext, timeProvider, authOptions), Substitute.For<IAuditService>(),
            new RoleAuthorityResolver(_dbContext), new PlatformOperatorGuard(_dbContext),
            Substitute.For<IFileStorageService>(), authOptions,
            Options.Create(new EmailOptions { FrontendBaseUrl = "https://example.com" }),
            Substitute.For<ILogger<AdminService>>());
    }
}
