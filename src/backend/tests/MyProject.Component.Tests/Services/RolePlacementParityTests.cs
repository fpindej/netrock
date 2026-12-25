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
using MyProject.Infrastructure.Tenancy;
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
/// levels (system roles, a platform role inside the tenant range, a role the Steward cannot manage),
/// with real users holding roles with verified and unverified emails, so respacing down, respacing
/// up, no room and the verified-holder rule are all reachable. Ranks are reset before every move.
/// </para>
/// </summary>
public class RolePlacementParityTests : IDisposable
{
    private static readonly string[] AdminPermissions =
    [
        AppPermissions.Roles.View, AppPermissions.Roles.Manage, AppPermissions.Users.View,
        AppPermissions.Users.ViewPii
    ];

    private static readonly string[] StewardPermissions =
    [
        AppPermissions.Roles.View, AppPermissions.Roles.Manage, AppPermissions.Users.View
    ];

    private readonly MyProjectDbContext _dbContext = TestDbContextFactory.Create();
    private readonly Dictionary<string, ApplicationRole> _roles = [];
    private readonly Dictionary<Guid, int> _ranks = [];

    public RolePlacementParityTests()
    {
        AddRole(AppRoles.Superuser);
        AddRole(AppRoles.Admin, AdminPermissions);
        AddRole("Observer", [AppPermissions.Roles.View], rank: 180);
        AddRole("Steward", StewardPermissions, rank: 150);
        AddRole("Lead", rank: 149);
        AddRole("Alpha", rank: 102);
        AddRole("Gamma", rank: 102);
        AddRole("Beta", [AppPermissions.Users.ViewPii], rank: 101);
        AddRole(AppRoles.User);
        AddRole("Delta", rank: 99);
        AddRole("Epsilon", rank: 98);
        AddRole("Kappa", rank: 61);
        AddRole("Operator", rank: 60, scope: RoleScope.Platform);
        AddRole("Zero");
        AddRole("Auditor");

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

    /// <summary>The callers: each rank that moves roles, one without roles.manage, one without roles.</summary>
    private static readonly string[] Callers = [AppRoles.Superuser, AppRoles.Admin, "Steward", "Observer", "None"];

    private static readonly string[] Movers =
    [
        AppRoles.Superuser, AppRoles.Admin, "Observer", "Steward", "Lead", "Alpha", "Gamma", "Beta", AppRoles.User,
        "Delta", "Epsilon", "Kappa", "Operator", "Zero", "Auditor"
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
        var placements = (await service.GetRolePlacementsAsync(mover.Id, callerId)).Value;
        Assert.Equal(mover.Scope == RoleScope.Platform, placements.Options.Count == 0);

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
            foreach (var mover in Movers)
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
                // An endpoint-level lock: the move endpoint refuses the caller with a 403
                Assert.DoesNotContain(AppPermissions.Roles.Manage, PermissionsOf(callerRole));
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
    /// with no anchor: <c>Below</c> the lowest tenant role over it, or <c>Above</c> the highest under it.
    /// </summary>
    private (Guid? AnchorRoleId, RolePlacement Placement) CurrentGapSpelling(ApplicationRole mover)
    {
        var tenant = _roles.Values.Where(r => r.Id != mover.Id && r.Scope == RoleScope.Tenant).ToList();
        var upper = tenant.Where(r => r.Rank > mover.Rank).MinBy(r => r.Rank);
        if (upper is not null)
        {
            return (upper.Id, RolePlacement.Below);
        }

        return (tenant.Where(r => r.Rank < mover.Rank).MaxBy(r => r.Rank)!.Id, RolePlacement.Above);
    }

    /// <summary>A tenant role on the level right under the anchor's, among every role but the mover.</summary>
    private ApplicationRole? NextLowerAnchor(ApplicationRole mover, Guid? anchorRoleId)
    {
        var others = _roles.Values.Where(r => r.Id != mover.Id).ToList();
        var anchorRank = others.Single(r => r.Id == anchorRoleId).Rank;
        var nextRank = others.Where(r => r.Rank < anchorRank).Select(r => (int?)r.Rank).Max();
        return others.FirstOrDefault(r => r.Rank == nextRank && r.Scope == RoleScope.Tenant);
    }

    private static void AssertRefused(Result<RolePositionOutput> result, Error error, ErrorType errorType)
    {
        Assert.True(result.IsFailure);
        Assert.Equal(error, result.Error);
        Assert.Equal(errorType, result.ErrorType);
    }

    private int StoredRank(Guid roleId)
        => _dbContext.Roles.AsNoTracking().Single(r => r.Id == roleId).Rank;

    private IEnumerable<string> PermissionsOf(string roleName)
        => roleName == "None"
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

    private void AddRole(string name, string[]? permissions = null, int? rank = null, RoleScope? scope = null)
    {
        var role = TestRoles.Create(name);
        role.Rank = rank ?? role.Rank;
        role.Scope = scope ?? role.Scope;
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
            new PermissionEscalationGuard(new RoleAuthorityResolver(_dbContext), new TenantContext()),
            new RoleAuthorityResolver(_dbContext), new TenantContext(),
            Substitute.For<ILogger<RoleManagementService>>());
}
