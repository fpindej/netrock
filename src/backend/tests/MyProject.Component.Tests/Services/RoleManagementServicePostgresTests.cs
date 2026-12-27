using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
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
/// Platform role management on PostgreSQL: the serializable set-permissions and placement
/// transactions over real platform-scope fixtures, next to the legacy tenant-scope <c>User</c> role the
/// database fixture stores and, where noted, legacy tenant roles that must change nothing.
/// </summary>
public class RoleManagementServicePostgresTests
{
    [PostgresFact]
    public async Task SetPermissions_OverlappingReplacementsOfEmptyRole_OnlyWinnerGrantsPersist()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var role = PlatformRole("CustomRole", 0);
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "admin" });
            seed.Roles.Add(role);
            SeedPlatformCaller(seed, callerId, 200,
                AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage);
        }

        // Both writers pass the empty-grants check before either saves. There are no old
        // claims to delete, so the role stamp must detect the competing commit.
        var competingWrite = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<IdentityRoleClaim<Guid>>()
                .Any(e => e.State == EntityState.Added && e.Entity.RoleId == role.Id),
            async () =>
            {
                await using var winner = database.CreateContext();
                var result = await ReplaceAsync(winner, role.Id, callerId, AppPermissions.PlatformUsers.View);
                Assert.True(result.IsSuccess);
            });

        await using var loser = database.CreateContext(competingWrite);
        var conflict = await ReplaceAsync(loser, role.Id, callerId, AppPermissions.PlatformUsers.Manage);

        Assert.True(competingWrite.Ran);
        Assert.Equal(ErrorMessages.Roles.PermissionsUpdateConflict, conflict.Error);
        await using var verify = database.CreateContext();
        var stored = await verify.Roles.SingleAsync(r => r.Id == role.Id);
        Assert.NotEqual(role.ConcurrencyStamp, stored.ConcurrencyStamp);
        var grants = await verify.RoleClaims
            .Where(c => c.RoleId == role.Id && c.ClaimType == AppPermissions.ClaimType)
            .Select(c => c.ClaimValue).ToListAsync();
        Assert.Equal([AppPermissions.PlatformUsers.View], grants);
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SetPermissions_AuthorityLostDuringRetry_RefusesWithoutRotatingHolders(bool raiseTarget)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var holder = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = "holder",
            EmailConfirmed = true,
            SecurityStamp = "original"
        };
        var role = PlatformRole("CustomRole", 0);
        ApplicationRole admin;
        await using (var seed = database.CreateContext())
        {
            seed.Users.AddRange(holder, new ApplicationUser { Id = callerId, UserName = "admin" });
            seed.Roles.Add(role);
            seed.UserRoles.Add(new IdentityUserRole<Guid> { RoleId = role.Id, UserId = holder.Id });
            admin = SeedPlatformCaller(seed, callerId, 200,
                AppPermissions.PlatformRoles.Manage, AppPermissions.PlatformUsers.View);
        }

        // A competing edit changes the role stamp but leaves the client's expected grants
        // intact. The retry must check both sides of the authority decision again.
        var competingWrite = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<IdentityRoleClaim<Guid>>()
                .Any(e => e.State == EntityState.Added && e.Entity.RoleId == role.Id),
            async () =>
            {
                await using var other = database.CreateContext();
                var target = await other.Roles.SingleAsync(r => r.Id == role.Id);
                target.ConcurrencyStamp = Guid.NewGuid().ToString();
                if (raiseTarget)
                {
                    target.Rank = admin.Rank;
                }
                else
                {
                    var grant = await other.RoleClaims.SingleAsync(c => c.RoleId == admin.Id
                        && c.ClaimValue == AppPermissions.PlatformUsers.View);
                    other.RoleClaims.Remove(grant);
                }

                await other.SaveChangesAsync();
            });

        var cache = Substitute.For<HybridCache>();
        var audit = Substitute.For<IAuditService>();
        await using var context = database.CreateContext(competingWrite);
        var refused = await ReplaceAsync(context, role.Id, callerId, AppPermissions.PlatformUsers.View, cache, audit);

        Assert.True(competingWrite.Ran);
        Assert.Equal(raiseTarget ? ErrorMessages.Roles.RankInsufficient : ErrorMessages.Roles.CannotGrantUnheldPermission,
            refused.Error);
        Assert.Empty(audit.ReceivedCalls());
        Assert.Empty(cache.ReceivedCalls());
        await using var verify = database.CreateContext();
        Assert.False(await verify.RoleClaims.AnyAsync(c => c.RoleId == role.Id));
        Assert.Equal(holder.SecurityStamp, (await verify.Users.SingleAsync(u => u.Id == holder.Id)).SecurityStamp);
    }

    [PostgresFact]
    public async Task SetPermissions_LegacyTenantRole_IsNotFoundAndKeepsItsClaims()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var legacy = TestRoles.Create("LegacyRole");
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "operator" });
            seed.Roles.Add(legacy);
            seed.RoleClaims.Add(new IdentityRoleClaim<Guid>
            {
                RoleId = legacy.Id,
                ClaimType = AppPermissions.ClaimType,
                ClaimValue = AppPermissions.Roles.View
            });
            SeedPlatformCaller(seed, callerId, 200,
                AppPermissions.PlatformRoles.Manage, AppPermissions.PlatformUsers.View);
        }

        await using var context = database.CreateContext();
        var refused = await ReplaceAsync(context, legacy.Id, callerId, AppPermissions.PlatformUsers.View);

        Assert.Equal(ErrorMessages.Roles.RoleNotFound, refused.Error);
        Assert.Equal(ErrorType.NotFound, refused.ErrorType);
        await using var verify = database.CreateContext();
        Assert.Equal(legacy.ConcurrencyStamp, (await verify.Roles.SingleAsync(r => r.Id == legacy.Id)).ConcurrencyStamp);
        Assert.Equal([AppPermissions.Roles.View], await verify.RoleClaims
            .Where(c => c.RoleId == legacy.Id).Select(c => c.ClaimValue).ToListAsync());
    }

    [PostgresFact]
    public async Task SetPosition_LegacyTenantRolesInTheGap_AreIgnoredAndNeverWritten()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var upper = PlatformRole("Upper", 102);
        var lower = PlatformRole("Lower", 101);
        var floor = PlatformRole("Floor", 100);
        var auditor = PlatformRole("Auditor", 0);
        var legacy = TestRoles.Create("LegacyTie");
        legacy.Rank = 101;
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "operator", EmailConfirmed = true });
            seed.Roles.AddRange(upper, lower, floor, auditor, legacy);
            seed.RoleClaims.Add(new IdentityRoleClaim<Guid>
            {
                RoleId = floor.Id,
                ClaimType = AppPermissions.ClaimType,
                ClaimValue = AppPermissions.PlatformUsers.Manage
            });
            SeedPlatformCaller(seed, callerId, 200, AppPermissions.PlatformRoles.Manage);
        }

        await using var context = database.CreateContext();
        var service = CreateService(context);
        var result = await service.SetRolePositionAsync(auditor.Id,
            new SetRolePositionInput(upper.Id, RolePlacement.Below), callerId);

        // Floor is fixed (unheld permission), so Upper is raised; the legacy tie at 101 is no level
        Assert.True(result.IsSuccess);
        Assert.Equal(102, result.Value.Rank);
        Assert.Equal([upper.Id], result.Value.RespacedRoleIds);
        await using var verify = database.CreateContext();
        var ranks = await verify.Roles.AsNoTracking().ToDictionaryAsync(r => r.Id);
        Assert.Equal((103, 101, 100, 102), (ranks[upper.Id].Rank, ranks[lower.Id].Rank, ranks[floor.Id].Rank,
            ranks[auditor.Id].Rank));
        Assert.Equal((101, legacy.ConcurrencyStamp), (ranks[legacy.Id].Rank, ranks[legacy.Id].ConcurrencyStamp));
        Assert.Equal(100, ranks[database.UserRoleId].Rank);

        var anchoredOnLegacy = await service.SetRolePositionAsync(auditor.Id,
            new SetRolePositionInput(legacy.Id, RolePlacement.SameAs), callerId);
        Assert.Equal(ErrorMessages.Roles.PositionAnchorNotFound, anchoredOnLegacy.Error);
        var movedLegacy = await service.SetRolePositionAsync(legacy.Id,
            new SetRolePositionInput(null, RolePlacement.NoAuthority), callerId);
        Assert.Equal(ErrorMessages.Roles.RoleNotFound, movedLegacy.Error);
    }

    [PostgresFact]
    public async Task FirstCustomRole_UnderOnlySuperuser_ReportsAndTakesTheRanksBelowTheCeiling()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var superuser = TestRoles.Create(AppRoles.Superuser);
        var auditor = PlatformRole("Auditor", 0);
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "operator", EmailConfirmed = true });
            seed.Roles.AddRange(superuser, auditor);
            seed.UserRoles.Add(new IdentityUserRole<Guid> { UserId = callerId, RoleId = superuser.Id });
            await seed.SaveChangesAsync();
        }

        await using var context = database.CreateContext();
        var service = CreateService(context);

        // The detail reports what the mutations below accept
        var detail = (await service.GetRoleDetailAsync(auditor.Id, callerId)).Value;
        Assert.True(detail.CanManage);
        var range = detail.RankRange;
        Assert.Equal(new RankRangeOutput(0, RoleRankRules.TenantRankCeiling - 1, true), range);
        Assert.NotNull(range);
        Assert.Equal(AppPermissions.Platform, detail.GrantablePermissions);

        // The operator role is the only other level: it anchors the gap under it but never moves
        var options = (await service.GetRolePlacementsAsync(auditor.Id, callerId)).Value.Options;
        Assert.Equal(
            [
                (superuser.Id, RolePlacement.Above, false),
                (superuser.Id, RolePlacement.SameAs, false),
                (superuser.Id, RolePlacement.Below, true),
                ((Guid?)null, RolePlacement.NoAuthority, false)
            ],
            options.Select(o => (o.AnchorRoleId, o.Placement, o.CanPlace)));
        Assert.Equal(ErrorMessages.Roles.RankOutOfRange, (await service.SetRolePositionAsync(auditor.Id,
            new SetRolePositionInput(superuser.Id, RolePlacement.Above), callerId)).Error);

        var placed = await service.SetRolePositionAsync(auditor.Id,
            new SetRolePositionInput(superuser.Id, RolePlacement.Below), callerId);

        Assert.True(placed.IsSuccess);
        Assert.Equal(150, placed.Value.Rank);
        Assert.Empty(placed.Value.RespacedRoleIds);
        await using (var verify = database.CreateContext())
        {
            var ranks = await verify.Roles.AsNoTracking().ToDictionaryAsync(r => r.Id);
            Assert.Equal(150, ranks[auditor.Id].Rank);
            Assert.Equal((300, superuser.ConcurrencyStamp), (ranks[superuser.Id].Rank, ranks[superuser.Id].ConcurrencyStamp));
            Assert.Equal(100, ranks[database.UserRoleId].Rank);
        }

        // The range is strict: the ceiling itself is refused, the rank just under it is accepted
        await using var later = database.CreateContext();
        var laterService = CreateService(later);
        Assert.Equal(ErrorMessages.Roles.RankOutOfRange, (await laterService.UpdateRoleAsync(auditor.Id,
            new UpdateRoleInput(null, null, RoleRankRules.TenantRankCeiling), callerId)).Error);
        Assert.True((await laterService.UpdateRoleAsync(auditor.Id,
            new UpdateRoleInput(null, null, range.Max), callerId)).IsSuccess);
        Assert.True((await laterService.SetRolePermissionsAsync(auditor.Id,
            new SetRolePermissionsInput(detail.GrantablePermissions), callerId)).IsSuccess);
    }

    /// <summary>A custom platform role at the given rank.</summary>
    private static ApplicationRole PlatformRole(string name, int rank)
    {
        var role = TestRoles.Create(name);
        role.Scope = RoleScope.Platform;
        role.Rank = rank;
        return role;
    }

    /// <summary>
    /// Assigns the caller a custom platform role at <paramref name="rank"/> granting
    /// <paramref name="permissions"/>, saved on <paramref name="seed"/>.
    /// </summary>
    private static ApplicationRole SeedPlatformCaller(MyProjectDbContext seed, Guid callerId, int rank,
        params string[] permissions)
    {
        var role = PlatformRole("PlatformAdmin", rank);
        seed.Roles.Add(role);
        seed.UserRoles.Add(new IdentityUserRole<Guid> { UserId = callerId, RoleId = role.Id });
        seed.RoleClaims.AddRange(permissions.Select(permission => new IdentityRoleClaim<Guid>
        {
            RoleId = role.Id,
            ClaimType = AppPermissions.ClaimType,
            ClaimValue = permission
        }));
        seed.SaveChanges();
        return role;
    }

    private static async Task<Result> ReplaceAsync(MyProjectDbContext context, Guid roleId, Guid callerId,
        string permission, HybridCache? cache = null, IAuditService? audit = null)
        => await CreateService(context, cache, audit).SetRolePermissionsAsync(roleId,
            new SetRolePermissionsInput([permission], ExpectedPermissions: []), callerId);

    private static RoleManagementService CreateService(MyProjectDbContext context, HybridCache? cache = null,
        IAuditService? audit = null)
    {
        var manager = new RoleManager<ApplicationRole>(
            new RoleStore<ApplicationRole, MyProjectDbContext, Guid>(context),
            [new RoleValidator<ApplicationRole>()], new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(), NullLogger<RoleManager<ApplicationRole>>.Instance);
        var resolver = new RoleAuthorityResolver(context);
        return new RoleManagementService(manager, context, cache ?? Substitute.For<HybridCache>(),
            audit ?? Substitute.For<IAuditService>(), new PermissionEscalationGuard(resolver),
            resolver, NullLogger<RoleManagementService>.Instance);
    }
}
