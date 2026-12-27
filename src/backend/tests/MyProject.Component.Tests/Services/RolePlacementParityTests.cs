using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Application.Identity.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Admin.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Parity between the placement read model and the move: for every caller, every role and every
/// place <c>GET /api/v1/admin/roles/{id}/placements</c> lists, the move
/// (<c>PUT /api/v1/admin/roles/{id}/position</c>) of that role to that place succeeds exactly when the
/// place reports <c>canPlace</c>, shifts exactly <c>respacedRoleCount</c> roles, and otherwise fails
/// with the error code of the reported reason. <c>CurrentPosition</c> maps to the no-op 200 and
/// <c>RolesManageNotHeld</c> to the endpoint's 403 (pinned in <c>AdminControllerTests</c>). The other
/// spelling of every gap (<c>Above</c> the next lower level) gives the same outcome.
/// <para>
/// The fixture packs levels at adjacent ranks (149/150, 101/102, 98/99/100, 60/61) around fixed
/// levels (the system operator role, which also anchors places, platform roles granting a permission no custom caller holds, a
/// role the Steward cannot manage), with real users holding roles with verified and unverified
/// emails, so respacing down, respacing up, no room and the verified-holder rule are all reachable.
/// Ranks are reset before every move.
/// </para>
/// <para>
/// Every placed role is platform-scope. The built-in Admin and User and two tenant custom roles stay
/// stored as legacy data inside the range: they report not found as movers, never appear as anchors,
/// and a caller holding only the legacy Admin role (with <c>roles.manage</c>) has no authority.
/// </para>
/// </summary>
public class RolePlacementParityTests : IDisposable
{
    private static readonly string[] DirectorPermissions =
    [
        AppPermissions.PlatformRoles.View, AppPermissions.PlatformRoles.Manage, AppPermissions.PlatformUsers.View,
        AppPermissions.PlatformUsers.ViewPii
    ];

    private static readonly string[] StewardPermissions =
    [
        AppPermissions.PlatformRoles.View, AppPermissions.PlatformRoles.Manage, AppPermissions.PlatformUsers.View
    ];

    private readonly MyProjectDbContext _dbContext = TestDbContextFactory.Create();
    private readonly Dictionary<string, ApplicationRole> _roles = [];
    private readonly Dictionary<Guid, int> _ranks = [];

    public RolePlacementParityTests()
    {
        AddRole(AppRoles.Superuser);
        AddRole("Director", DirectorPermissions, rank: 200);
        AddRole("Observer", [AppPermissions.PlatformRoles.View], rank: 180);
        AddRole("Steward", StewardPermissions, rank: 150);
        AddRole("Lead", rank: 149);
        AddRole("Alpha", rank: 102);
        AddRole("Gamma", rank: 102);
        AddRole("Beta", [AppPermissions.PlatformUsers.ViewPii], rank: 101);
        AddRole("Member", [AppPermissions.PlatformUsers.Manage], rank: 100);
        AddRole("Delta", rank: 99);
        AddRole("Epsilon", rank: 98);
        AddRole("Kappa", rank: 61);
        AddRole("Gate", [AppPermissions.PlatformUsers.Manage], rank: 60);
        AddRole("Zero");
        AddRole("Auditor");

        // Legacy tenant-scope data inside the range, holding the tenant grants that once managed roles
        AddRole(AppRoles.Admin, [AppPermissions.Roles.View, AppPermissions.Roles.Manage, AppPermissions.Users.View]);
        AddRole(AppRoles.User);
        AddRole("LegacyMid", rank: 125, scope: RoleScope.Tenant);
        AddRole("LegacyLow", rank: 100, scope: RoleScope.Tenant);

        AddHolder("Alpha", emailConfirmed: true);
        AddHolder("Delta", emailConfirmed: false);
        AddHolder("Kappa", emailConfirmed: false);
        AddHolder("Lead", emailConfirmed: true);
        AddHolder("Zero", emailConfirmed: false);

        foreach (var role in _roles.Values)
        {
            _ranks[role.Id] = role.Rank;
        }

        _dbContext.ChangeTracker.Clear();
    }

    public void Dispose() => _dbContext.Dispose();

    /// <summary>
    /// The callers: each rank that moves roles, one without platform.roles.manage, one holding only the
    /// legacy Admin role, one without roles.
    /// </summary>
    private static readonly string[] Callers = [AppRoles.Superuser, "Director", "Steward", "Observer", AppRoles.Admin, "None"];

    private static readonly string[] Movers =
    [
        AppRoles.Superuser, "Director", "Observer", "Steward", "Lead", "Alpha", "Gamma", "Beta", "Member",
        "Delta", "Epsilon", "Kappa", "Gate", "Zero", "Auditor", AppRoles.Admin, AppRoles.User, "LegacyMid", "LegacyLow"
    ];

    public static TheoryData<string, string> Pairs()
    {
        var data = new TheoryData<string, string>();
        foreach (var caller in Callers)
        {
            foreach (var mover in Movers)
            {
                data.Add(caller, mover);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public async Task EveryPlace_MatchesTheMoveOutcome(string callerRole, string moverName)
    {
        var callerId = AddCaller(callerRole);
        var mover = _roles[moverName];
        var service = CreateService();

        await ResetRanksAsync();
        var read = await service.GetRolePlacementsAsync(mover.Id, callerId);
        if (mover.Scope != RoleScope.Platform)
        {
            // Legacy data: neither readable nor movable, and nothing is written
            AssertRefused(read, ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound);
            // A caller without platform.roles.manage is refused before the role is read
            var holdsRolesManage = (await new RoleAuthorityResolver(_dbContext).ResolvePlatformAsync(callerId))
                .Permissions.Contains(AppPermissions.PlatformRoles.Manage);
            var (error, errorType) = holdsRolesManage
                ? (ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound)
                : (ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden);
            AssertRefused(await service.SetRolePositionAsync(mover.Id,
                    new SetRolePositionInput(null, RolePlacement.NoAuthority), callerId),
                error, errorType);
            Assert.Equal(_ranks[mover.Id], StoredRank(mover.Id));
            return;
        }

        var placements = read.Value;
        Assert.NotEmpty(placements.Options);
        Assert.DoesNotContain(placements.Options, o => o.AnchorRoleId is { } anchor && !IsAnchor(anchor));

        foreach (var option in placements.Options)
        {
            Assert.Equal(option.CanPlace, option.LockReason is null);
            Assert.True(option.RespacedRoleCount == 0 || option.CanPlace);

            var (anchorRoleId, placement) = option.AnchorRoleId is null && option.Placement == RolePlacement.SameAs
                ? CurrentGapSpelling(mover)
                : (option.AnchorRoleId, option.Placement);

            await ResetRanksAsync();
            var result = await service.SetRolePositionAsync(mover.Id,
                new SetRolePositionInput(anchorRoleId, placement), callerId);

            AssertMatches(option, result, callerRole, mover);
            if (result.IsSuccess)
            {
                Assert.DoesNotContain(_roles.Values, role => role.Scope != RoleScope.Platform
                                                              && StoredRank(role.Id) != _ranks[role.Id]);
            }

            if (option.Placement == RolePlacement.Below && NextLowerAnchor(mover, option.AnchorRoleId) is { } lower)
            {
                await ResetRanksAsync();
                var other = await service.SetRolePositionAsync(mover.Id,
                    new SetRolePositionInput(lower.Id, RolePlacement.Above), callerId);

                Assert.Equal((result.IsSuccess, result.Error), (other.IsSuccess, other.Error));
                if (result.IsSuccess)
                {
                    Assert.Equal(result.Value.Rank, other.Value.Rank);
                    Assert.Equal(result.Value.RespacedRoleIds, other.Value.RespacedRoleIds);
                }
            }
        }
    }

    [Fact]
    public async Task Fixture_ReachesRespacingBothWaysNoRoomAndUnverifiedHolders()
    {
        var reasons = new HashSet<RolePlacementLockReason?>();
        var (respaced, lowered, raised) = (0, 0, 0);
        foreach (var callerRole in Callers)
        {
            var callerId = AddCaller(callerRole);
            foreach (var mover in Movers.Where(name => _roles[name].Scope == RoleScope.Platform))
            {
                var service = CreateService();
                await ResetRanksAsync();
                var options = (await service.GetRolePlacementsAsync(_roles[mover].Id, callerId)).Value.Options;
                reasons.UnionWith(options.Select(o => o.LockReason));
                respaced += options.Count(o => o.RespacedRoleCount > 0);

                foreach (var option in options.Where(o => o.RespacedRoleCount > 0))
                {
                    await ResetRanksAsync();
                    var moved = await service.SetRolePositionAsync(_roles[mover].Id,
                        new SetRolePositionInput(option.AnchorRoleId, option.Placement), callerId);
                    var shifted = moved.Value.RespacedRoleIds.Select(id => StoredRank(id) - _ranks[id]).ToList();
                    lowered += shifted.Any(delta => delta < 0) ? 1 : 0;
                    raised += shifted.Any(delta => delta > 0) ? 1 : 0;
                }
            }
        }

        Assert.Equal(Enum.GetValues<RolePlacementLockReason>().Cast<RolePlacementLockReason?>().Append(null).Order(),
            reasons.Order());
        Assert.True(respaced > 0);
        Assert.True(lowered > 0 && raised > 0, $"lowered {lowered}, raised {raised}");
    }

    private void AssertMatches(RolePlacementOptionOutput option, Result<RolePositionOutput> result, string callerRole,
        ApplicationRole mover)
    {
        switch (option.LockReason)
        {
            case null:
                Assert.True(result.IsSuccess);
                Assert.Equal(option.RespacedRoleCount, result.Value.RespacedRoleIds.Count);
                Assert.Equal(result.Value.Rank, StoredRank(mover.Id));
                break;
            case RolePlacementLockReason.RolesManageNotHeld:
                // The move refuses the caller at its caller gate, like the endpoint
                Assert.DoesNotContain(AppPermissions.PlatformRoles.Manage, PlatformPermissionsOf(callerRole));
                AssertRefused(result, ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden);
                break;
            case RolePlacementLockReason.SystemRoleFixed:
                AssertRefused(result, ErrorMessages.Roles.SystemRoleRankCannotBeChanged, ErrorType.Validation);
                break;
            case RolePlacementLockReason.RankAtOrAboveCaller:
                AssertRefused(result, ErrorMessages.Roles.RankInsufficient, ErrorType.Validation);
                break;
            case RolePlacementLockReason.PermissionsNotHeld:
                AssertRefused(result, ErrorMessages.Roles.TargetPermissionsUnheld, ErrorType.Forbidden);
                break;
            case RolePlacementLockReason.CurrentPosition:
                Assert.True(result.IsSuccess);
                Assert.Equal(_ranks[mover.Id], result.Value.Rank);
                Assert.Empty(result.Value.RespacedRoleIds);
                break;
            case RolePlacementLockReason.AtOrAboveCallerRank:
                Assert.True(result.IsFailure);
                Assert.Contains(result.Error, new[] { ErrorMessages.Roles.RankInsufficient, ErrorMessages.Roles.RankOutOfRange });
                break;
            case RolePlacementLockReason.HoldersNotVerified:
                AssertRefused(result, ErrorMessages.Roles.RankRequiresVerifiedHolders, ErrorType.Validation);
                break;
            case RolePlacementLockReason.NoRoom:
                AssertRefused(result, ErrorMessages.Roles.PositionNoRoom, ErrorType.Validation);
                break;
            default:
                Assert.Fail($"Unexpected lock reason {option.LockReason}");
                break;
        }
    }

    /// <summary>
    /// A real spelling of the current place of a role alone on its level, which the read model lists
    /// with no anchor: <c>Below</c> the lowest platform role over it, or <c>Above</c> the highest under it.
    /// </summary>
    private (Guid? AnchorRoleId, RolePlacement Placement) CurrentGapSpelling(ApplicationRole mover)
    {
        var anchors = _roles.Values.Where(r => r.Id != mover.Id && IsAnchor(r.Id)).ToList();
        var upper = anchors.Where(r => r.Rank > mover.Rank).MinBy(r => r.Rank);
        if (upper is not null)
        {
            return (upper.Id, RolePlacement.Below);
        }

        return (anchors.Where(r => r.Rank < mover.Rank).MaxBy(r => r.Rank)!.Id, RolePlacement.Above);
    }

    /// <summary>
    /// A platform role on the platform level right under the anchor's, among every role but the
    /// mover. Tenant-scope roles are no level.
    /// </summary>
    private ApplicationRole? NextLowerAnchor(ApplicationRole mover, Guid? anchorRoleId)
    {
        var others = _roles.Values.Where(r => r.Id != mover.Id && r.Scope == RoleScope.Platform).ToList();
        var anchorRank = others.Single(r => r.Id == anchorRoleId).Rank;
        var nextRank = others.Where(r => r.Rank < anchorRank).Select(r => (int?)r.Rank).Max();
        return others.FirstOrDefault(r => r.Rank == nextRank && IsAnchor(r.Id));
    }

    /// <summary>Whether the role may anchor a place: any platform role, the system Superuser included.</summary>
    private bool IsAnchor(Guid roleId)
        => _roles.Values.Single(r => r.Id == roleId) is { Scope: RoleScope.Platform };

    private static void AssertRefused<T>(Result<T> result, Error error, ErrorType errorType)
    {
        Assert.True(result.IsFailure);
        Assert.Equal(error, result.Error);
        Assert.Equal(errorType, result.ErrorType);
    }

    private int StoredRank(Guid roleId)
        => _dbContext.Roles.AsNoTracking().Single(r => r.Id == roleId).Rank;

    /// <summary>The permissions the caller's role grants on a platform request: none from a tenant-scope role.</summary>
    private IEnumerable<string> PlatformPermissionsOf(string roleName)
        => roleName == "None" || _roles[roleName].Scope != RoleScope.Platform
            ? []
            : _dbContext.RoleClaims.Where(c => c.RoleId == _roles[roleName].Id).Select(c => c.ClaimValue ?? "").ToList();

    private async Task ResetRanksAsync()
    {
        _dbContext.ChangeTracker.Clear();
        foreach (var role in await _dbContext.Roles.ToListAsync())
        {
            role.Rank = _ranks[role.Id];
        }

        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
    }

    /// <summary>
    /// Adds a role: a built-in name keeps its definition (the legacy Admin and User are tenant-scope),
    /// any other name is a custom platform role unless <paramref name="scope"/> says otherwise.
    /// </summary>
    private void AddRole(string name, string[]? permissions = null, int? rank = null, RoleScope? scope = null)
    {
        var role = TestRoles.Create(name);
        role.Rank = rank ?? role.Rank;
        role.Scope = scope ?? (role.IsSystem ? role.Scope : RoleScope.Platform);
        _dbContext.Roles.Add(role);
        _dbContext.RoleClaims.AddRange((permissions ?? []).Select(permission => new IdentityRoleClaim<Guid>
        {
            RoleId = role.Id,
            ClaimType = AppPermissions.ClaimType,
            ClaimValue = permission
        }));
        _dbContext.SaveChanges();
        _roles[name] = role;
    }

    private Guid AddUser(bool emailConfirmed)
    {
        var id = Guid.NewGuid();
        _dbContext.Users.Add(new ApplicationUser
        {
            Id = id,
            UserName = $"{id:N}@test.com",
            SecurityStamp = Guid.NewGuid().ToString(),
            EmailConfirmed = emailConfirmed
        });
        _dbContext.SaveChanges();
        return id;
    }

    private void AddHolder(string roleName, bool emailConfirmed)
    {
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = AddUser(emailConfirmed), RoleId = _roles[roleName].Id });
        _dbContext.SaveChanges();
    }

    private Guid AddCaller(string roleName)
    {
        var id = AddUser(emailConfirmed: true);
        if (roleName != "None")
        {
            _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = _roles[roleName].Id });
            _dbContext.SaveChanges();
        }

        _dbContext.ChangeTracker.Clear();
        return id;
    }

    private RoleManagementService CreateService() =>
        new(new RoleManager<ApplicationRole>(
                new RoleStore<ApplicationRole, MyProjectDbContext, Guid>(_dbContext),
                [new RoleValidator<ApplicationRole>()], new UpperInvariantLookupNormalizer(),
                new IdentityErrorDescriber(), NullLogger<RoleManager<ApplicationRole>>.Instance),
            _dbContext, Substitute.For<HybridCache>(), Substitute.For<IAuditService>(),
            new PermissionEscalationGuard(),
            new RoleAuthorityResolver(_dbContext), TimeProvider.System, Substitute.For<ILogger<RoleManagementService>>());
}
