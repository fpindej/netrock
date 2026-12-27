using System.Text.Json.Nodes;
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
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;
using Npgsql;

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
            SeedPlatformCaller(seed, callerId, 200, AppPermissions.PlatformRoles.Manage,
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
    [InlineData(AuthorityLoss.TargetRaised)]
    [InlineData(AuthorityLoss.GrantRevoked)]
    [InlineData(AuthorityLoss.RolesManageRevoked)]
    public async Task SetPermissions_AuthorityLostDuringRetry_RefusesWithoutRotatingHolders(AuthorityLoss loss)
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
                if (loss == AuthorityLoss.TargetRaised)
                {
                    target.Rank = admin.Rank;
                }
                else
                {
                    var revoked = loss == AuthorityLoss.GrantRevoked
                        ? AppPermissions.PlatformUsers.View
                        : AppPermissions.PlatformRoles.Manage;
                    var grant = await other.RoleClaims.SingleAsync(c => c.RoleId == admin.Id && c.ClaimValue == revoked);
                    other.RoleClaims.Remove(grant);
                }

                await other.SaveChangesAsync();
            });

        var cache = Substitute.For<HybridCache>();
        await using var context = database.CreateContext(competingWrite);
        var refused = await ReplaceAsync(context, role.Id, callerId, AppPermissions.PlatformUsers.View, cache);

        Assert.True(competingWrite.Ran);
        Assert.Equal(loss switch
        {
            AuthorityLoss.TargetRaised => ErrorMessages.Roles.RankInsufficient,
            AuthorityLoss.GrantRevoked => ErrorMessages.Roles.CannotGrantUnheldPermission,
            _ => ErrorMessages.Auth.InsufficientPermissions
        }, refused.Error);
        Assert.Empty(cache.ReceivedCalls());
        await using var verify = database.CreateContext();
        Assert.False(await verify.AuditEvents.AnyAsync(e => e.Action == AuditActions.AdminSetRolePermissions));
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

    [PostgresFact]
    public async Task SetPermissions_HoldsTheCallerRow_SoAnAdministrativeLockWaitsForTheCommit()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var role = PlatformRole("CustomRole", 0);
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "admin" });
            seed.Roles.Add(role);
            SeedPlatformCaller(seed, callerId, 200,
                AppPermissions.PlatformRoles.Manage, AppPermissions.PlatformUsers.View);
        }

        // An administrative lock takes the account row FOR UPDATE. While the change is open it must wait,
        // so it can only commit before the change's gate (which then refuses) or after the change.
        PostgresException? blocked = null;
        var lockAttempt = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<IdentityRoleClaim<Guid>>()
                .Any(e => e.State == EntityState.Added && e.Entity.RoleId == role.Id),
            async () => blocked = await TryLockAccountRowAsync(database, callerId));

        await using var context = database.CreateContext(lockAttempt);
        var result = await ReplaceAsync(context, role.Id, callerId, AppPermissions.PlatformUsers.View);

        Assert.True(lockAttempt.Ran);
        Assert.Equal(PostgresErrorCodes.LockNotAvailable, blocked?.SqlState);
        Assert.True(result.IsSuccess);
    }

    [PostgresFact]
    public async Task SetPermissions_CallerLockedBeforeTheRetry_RefusesWithoutChangeRotationOrAudit()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var holder = new ApplicationUser { Id = Guid.NewGuid(), UserName = "holder", SecurityStamp = "original" };
        var role = PlatformRole("CustomRole", 0);
        await using (var seed = database.CreateContext())
        {
            seed.Users.AddRange(holder, new ApplicationUser { Id = callerId, UserName = "admin" });
            seed.Roles.Add(role);
            seed.UserRoles.Add(new IdentityUserRole<Guid> { RoleId = role.Id, UserId = holder.Id });
            SeedPlatformCaller(seed, callerId, 200,
                AppPermissions.PlatformRoles.Manage, AppPermissions.PlatformUsers.View);
        }

        // The first attempt loses on the role stamp, and the caller is locked before the retry. The lock row
        // needs no write to the account row the attempt holds, so it commits at once.
        var competingWrite = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<IdentityRoleClaim<Guid>>()
                .Any(e => e.State == EntityState.Added && e.Entity.RoleId == role.Id),
            async () =>
            {
                await using var other = database.CreateContext();
                AddAdministrativeLock(other, callerId);
                var target = await other.Roles.SingleAsync(r => r.Id == role.Id);
                target.ConcurrencyStamp = Guid.NewGuid().ToString();
                await other.SaveChangesAsync();
            });

        var cache = Substitute.For<HybridCache>();
        await using var context = database.CreateContext(competingWrite);
        var refused = await ReplaceAsync(context, role.Id, callerId, AppPermissions.PlatformUsers.View, cache);

        Assert.True(competingWrite.Ran);
        Assert.Equal((ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden), (refused.Error, refused.ErrorType));
        Assert.Empty(cache.ReceivedCalls());
        await using var verify = database.CreateContext();
        Assert.False(await verify.AuditEvents.AnyAsync(e => e.Action == AuditActions.AdminSetRolePermissions));
        Assert.False(await verify.RoleClaims.AnyAsync(c => c.RoleId == role.Id));
        Assert.Equal(holder.SecurityStamp, (await verify.Users.SingleAsync(u => u.Id == holder.Id)).SecurityStamp);
        Assert.False(await verify.AuditEvents.AnyAsync(e => e.Action == AuditActions.AdminSetRolePermissions));
    }

    [PostgresFact]
    public async Task SetPermissions_CommitAcknowledgementLost_ReportsTheCommitWithOneAuditEvent()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var holder = new ApplicationUser { Id = Guid.NewGuid(), UserName = "holder", SecurityStamp = "original" };
        var role = PlatformRole("CustomRole", 0);
        await using (var seed = database.CreateContext())
        {
            seed.Users.AddRange(holder, new ApplicationUser { Id = callerId, UserName = "admin" });
            seed.Roles.Add(role);
            seed.UserRoles.Add(new IdentityUserRole<Guid> { RoleId = role.Id, UserId = holder.Id });
            SeedPlatformCaller(seed, callerId, 200,
                AppPermissions.PlatformRoles.Manage, AppPermissions.PlatformUsers.View);
        }

        // The commit succeeds but reports a dropped connection, and the caller is locked right after it.
        // The retry finds the committed audit event and reports the change instead of refusing or repeating it.
        var commitFailure = new FailFirstCommitAfterSuccessInterceptor(async () =>
        {
            await using var other = database.CreateContext();
            AddAdministrativeLock(other, callerId);
            await other.SaveChangesAsync();
        });
        var cache = Substitute.For<HybridCache>();
        await using var context = database.CreateContext(commitFailure);
        var result = await ReplaceAsync(context, role.Id, callerId, AppPermissions.PlatformUsers.View, cache);

        Assert.True(commitFailure.Fired);
        Assert.True(result.IsSuccess);
        await cache.Received().RemoveAsync(Arg.Is<string>(key => key.Contains(holder.Id.ToString())),
            Arg.Any<CancellationToken>());
        await using var verify = database.CreateContext();
        Assert.Equal([AppPermissions.PlatformUsers.View], await verify.RoleClaims
            .Where(c => c.RoleId == role.Id).Select(c => c.ClaimValue).ToListAsync());
        var auditEvent = await verify.AuditEvents.SingleAsync(e => e.Action == AuditActions.AdminSetRolePermissions);
        Assert.Equal((callerId, role.Id), (auditEvent.UserId, auditEvent.TargetEntityId));
        Assert.NotEqual(holder.SecurityStamp, (await verify.Users.SingleAsync(u => u.Id == holder.Id)).SecurityStamp);
    }

    [PostgresFact]
    public async Task SetPosition_CallerLockedBeforeTheRetry_RefusesWithoutMoveOrAudit()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var anchor = PlatformRole("Anchor", 120);
        var auditor = PlatformRole("Auditor", 0);
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "operator", EmailConfirmed = true });
            seed.Roles.AddRange(anchor, auditor);
            SeedPlatformCaller(seed, callerId, 200, AppPermissions.PlatformRoles.Manage);
        }

        var competingWrite = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<ApplicationRole>().Any(e => e.State == EntityState.Modified),
            async () =>
            {
                await using var other = database.CreateContext();
                AddAdministrativeLock(other, callerId);
                var moved = await other.Roles.SingleAsync(r => r.Id == auditor.Id);
                moved.ConcurrencyStamp = Guid.NewGuid().ToString();
                await other.SaveChangesAsync();
            });

        await using var context = database.CreateContext(competingWrite);
        var refused = await CreateService(context).SetRolePositionAsync(auditor.Id,
            new SetRolePositionInput(anchor.Id, RolePlacement.Below), callerId);

        Assert.True(competingWrite.Ran);
        Assert.Equal((ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden), (refused.Error, refused.ErrorType));
        await using var verify = database.CreateContext();
        Assert.Equal(0, (await verify.Roles.SingleAsync(r => r.Id == auditor.Id)).Rank);
        Assert.False(await verify.AuditEvents.AnyAsync(e => e.Action == AuditActions.AdminUpdateRole));
    }

    [PostgresFact]
    public async Task SetPosition_CommitAcknowledgementLost_ReportsTheMoveWithItsAuditEventsOnce()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var upper = PlatformRole("Upper", 152);
        var lower = PlatformRole("Lower", 151);
        var auditor = PlatformRole("Auditor", 0);
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "operator", EmailConfirmed = true });
            seed.Roles.AddRange(upper, lower, auditor);
            SeedPlatformCaller(seed, callerId, 200, AppPermissions.PlatformRoles.Manage);
        }

        // Without the receipt, the retry would see the move as done (current place) and report no respacing
        var commitFailure = new FailFirstCommitAfterSuccessInterceptor();
        await using var context = database.CreateContext(commitFailure);
        var result = await CreateService(context).SetRolePositionAsync(auditor.Id,
            new SetRolePositionInput(upper.Id, RolePlacement.Below), callerId);

        Assert.True(commitFailure.Fired);
        Assert.True(result.IsSuccess);
        Assert.Equal(151, result.Value.Rank);
        Assert.Equal([lower.Id], result.Value.RespacedRoleIds);
        await using var verify = database.CreateContext();
        var events = await verify.AuditEvents.Where(e => e.Action == AuditActions.AdminUpdateRole)
            .Select(e => e.TargetEntityId).ToListAsync();
        Assert.Equal(new Guid?[] { auditor.Id, lower.Id }.Order(), events.Order());
        Assert.Equal(150, (await verify.Roles.SingleAsync(r => r.Id == lower.Id)).Rank);
    }

    [PostgresFact]
    public async Task CreateRole_LockedCallerAtRankZero_IsRefused()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "admin" });
            SeedPlatformCaller(seed, callerId, 200, AppPermissions.PlatformRoles.Manage);
            AddAdministrativeLock(seed, callerId);
            await seed.SaveChangesAsync();
        }

        await using var context = database.CreateContext();
        var refused = await CreateService(context).CreateRoleAsync(new CreateRoleInput("Auditor", null, 0), callerId);

        Assert.Equal((ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden), (refused.Error, refused.ErrorType));
        await using var verify = database.CreateContext();
        Assert.False(await verify.Roles.AnyAsync(r => r.Name == "Auditor"));
    }

    [PostgresFact]
    public async Task CreateRole_NameTakenConcurrently_ReportsNameTaken()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "admin" });
            SeedPlatformCaller(seed, callerId, 200, AppPermissions.PlatformRoles.Manage);
        }

        // Both pass the name check; the competing create commits first
        var competingCreate = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<ApplicationRole>().Any(e => e.State == EntityState.Added),
            async () =>
            {
                await using var other = database.CreateContext();
                Assert.True((await CreateService(other).CreateRoleAsync(new CreateRoleInput("Auditor", null, 0),
                    callerId)).IsSuccess);
            });

        await using var context = database.CreateContext(competingCreate);
        var refused = await CreateService(context).CreateRoleAsync(new CreateRoleInput("Auditor", null, 0), callerId);

        Assert.True(competingCreate.Ran);
        Assert.Equal(ErrorMessages.Roles.RoleNameTaken, refused.Error);
        await using var verify = database.CreateContext();
        Assert.Equal(1, await verify.Roles.CountAsync(r => r.Name == "Auditor"));
    }

    [PostgresFact]
    public async Task UpdateRole_RenameRacedByACreate_ReportsNameTakenAndKeepsTheName()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var role = PlatformRole("Support", 0);
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "admin" });
            seed.Roles.Add(role);
            SeedPlatformCaller(seed, callerId, 200, AppPermissions.PlatformRoles.Manage);
        }

        var competingCreate = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<ApplicationRole>().Any(e => e.State == EntityState.Modified),
            async () =>
            {
                await using var other = database.CreateContext();
                Assert.True((await CreateService(other).CreateRoleAsync(new CreateRoleInput("Helpdesk", null, 0),
                    callerId)).IsSuccess);
            });

        await using var context = database.CreateContext(competingCreate);
        var refused = await CreateService(context).UpdateRoleAsync(role.Id,
            new UpdateRoleInput("Helpdesk", null, null), callerId);

        Assert.True(competingCreate.Ran);
        Assert.Equal(ErrorMessages.Roles.RoleNameTaken, refused.Error);
        await using var verify = database.CreateContext();
        Assert.Equal("Support", (await verify.Roles.SingleAsync(r => r.Id == role.Id)).Name);
    }

    [PostgresFact]
    public async Task SetPermissions_AdministrativeLockCommittedWhileWaitingAtTheGate_RetriesAndRefuses()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var role = PlatformRole("CustomRole", 0);
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "admin" });
            seed.Roles.Add(role);
            SeedPlatformCaller(seed, callerId, 200,
                AppPermissions.PlatformRoles.Manage, AppPermissions.PlatformUsers.View);
        }

        // Serializable: the attempt's snapshot predates the lock, so the gate fails it and the retry reads the lock
        var refused = await LockCallerWhileWaitingAsync(database, callerId, async context =>
            await ReplaceAsync(context, role.Id, callerId, AppPermissions.PlatformUsers.View));

        Assert.Equal((ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden), (refused.Error, refused.ErrorType));
        await using var verify = database.CreateContext();
        Assert.False(await verify.RoleClaims.AnyAsync(c => c.RoleId == role.Id));
        Assert.False(await verify.AuditEvents.AnyAsync(e => e.Action == AuditActions.AdminSetRolePermissions));
    }

    [PostgresFact]
    public async Task DeleteRole_AdministrativeLockCommittedWhileWaitingAtTheGate_Refuses()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var role = PlatformRole("CustomRole", 0);
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "admin" });
            seed.Roles.Add(role);
            SeedPlatformCaller(seed, callerId, 200, AppPermissions.PlatformRoles.Manage);
        }

        // Read committed: every statement after the gate's wait reads the committed lock
        var refused = await LockCallerWhileWaitingAsync(database, callerId,
            async context => await CreateService(context).DeleteRoleAsync(role.Id, callerId));

        Assert.Equal((ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden), (refused.Error, refused.ErrorType));
        await using var verify = database.CreateContext();
        Assert.True(await verify.Roles.AnyAsync(r => r.Id == role.Id));
        Assert.False(await verify.AuditEvents.AnyAsync(e => e.Action == AuditActions.AdminDeleteRole));
    }

    [PostgresFact]
    public async Task UpdateRole_RefusedByAValidator_CommitsNothing()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var role = PlatformRole("Support", 0);
        role.Description = "Before";
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "admin" });
            seed.Roles.Add(role);
            SeedPlatformCaller(seed, callerId, 200, AppPermissions.PlatformRoles.Manage);
        }

        await using var context = database.CreateContext();
        var refused = await CreateService(context, validator: new RefusingRoleValidator()).UpdateRoleAsync(role.Id,
            new UpdateRoleInput("Helpdesk", "After", 50), callerId);

        Assert.Equal(ErrorMessages.Roles.UpdateFailed, refused.Error);
        await using var verify = database.CreateContext();
        var stored = await verify.Roles.SingleAsync(r => r.Id == role.Id);
        Assert.Equal(("Support", "SUPPORT", "Before", 0, role.ConcurrencyStamp),
            (stored.Name, stored.NormalizedName, stored.Description, stored.Rank, stored.ConcurrencyStamp));
    }

    [PostgresFact]
    public async Task UpdateAndDelete_RoleChangedBeforeTheSave_RefuseWithoutAnException()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var role = PlatformRole("Support", 0);
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "admin" });
            seed.Roles.Add(role);
            SeedPlatformCaller(seed, callerId, 200, AppPermissions.PlatformRoles.Manage);
        }

        // A concurrent assignment writes the role stamp: the store's save then fails on the stamp it read
        RunOnceBeforeSaveInterceptor BumpStampBefore(EntityState state) => new(
            context => context.ChangeTracker.Entries<ApplicationRole>().Any(e => e.State == state),
            async () =>
            {
                await using var other = database.CreateContext();
                (await other.Roles.SingleAsync(r => r.Id == role.Id)).ConcurrencyStamp = Guid.NewGuid().ToString();
                await other.SaveChangesAsync();
            });

        var beforeUpdate = BumpStampBefore(EntityState.Modified);
        await using (var context = database.CreateContext(beforeUpdate))
        {
            var refused = await CreateService(context).UpdateRoleAsync(role.Id,
                new UpdateRoleInput("Helpdesk", "After", null), callerId);
            Assert.True(beforeUpdate.Ran);
            Assert.Equal(ErrorMessages.Roles.UpdateFailed, refused.Error);
        }

        var beforeDelete = BumpStampBefore(EntityState.Deleted);
        await using (var context = database.CreateContext(beforeDelete))
        {
            var refused = await CreateService(context).DeleteRoleAsync(role.Id, callerId);
            Assert.True(beforeDelete.Ran);
            Assert.Equal(ErrorMessages.Roles.DeleteFailed, refused.Error);
        }

        await using var verify = database.CreateContext();
        var stored = await verify.Roles.SingleAsync(r => r.Id == role.Id);
        Assert.Equal(("Support", (string?)null), (stored.Name, stored.Description));
    }

    [PostgresFact]
    public async Task CreateRole_CommitAcknowledgementLost_ReportsTheCreatedRoleWithOneAuditEvent()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "admin" });
            SeedPlatformCaller(seed, callerId, 200, AppPermissions.PlatformRoles.Manage);
        }

        // The commit succeeds but reports a dropped connection, and the caller is locked right after it.
        // Without the receipt, the retry would refuse the caller or find its own role holding the name.
        var commitFailure = new FailFirstCommitAfterSuccessInterceptor(async () =>
        {
            await using var other = database.CreateContext();
            AddAdministrativeLock(other, callerId);
            await other.SaveChangesAsync();
        });
        await using var context = database.CreateContext(commitFailure);
        var result = await CreateService(context).CreateRoleAsync(new CreateRoleInput("Auditor", null, 50), callerId);

        Assert.True(commitFailure.Fired);
        Assert.True(result.IsSuccess);
        await using var verify = database.CreateContext();
        var created = await verify.Roles.SingleAsync(r => r.Name == "Auditor");
        Assert.Equal((created.Id, 50), (result.Value, created.Rank));
        var auditEvent = await verify.AuditEvents.SingleAsync(e => e.Action == AuditActions.AdminCreateRole);
        Assert.Equal((callerId, AuditTargetTypes.Role, created.Id),
            (auditEvent.UserId, auditEvent.TargetEntityType, auditEvent.TargetEntityId));
        AssertMetadata("""{"role":"Auditor","rank":50,"authorityScope":"platform"}""", auditEvent);
    }

    [PostgresFact]
    public async Task UpdateRole_CommitAcknowledgementLost_ReportsTheUpdateWithItsPreviousNameAndRank()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var role = PlatformRole("Support", 0);
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "admin" });
            seed.Roles.Add(role);
            SeedPlatformCaller(seed, callerId, 200, AppPermissions.PlatformRoles.Manage);
        }

        // Without the receipt, the retry would see the new name and rank as unchanged and record neither
        var commitFailure = new FailFirstCommitAfterSuccessInterceptor();
        await using var context = database.CreateContext(commitFailure);
        var result = await CreateService(context).UpdateRoleAsync(role.Id,
            new UpdateRoleInput("Helpdesk", "After", 50), callerId);

        Assert.True(commitFailure.Fired);
        Assert.True(result.IsSuccess);
        await using var verify = database.CreateContext();
        var stored = await verify.Roles.SingleAsync(r => r.Id == role.Id);
        Assert.Equal(("Helpdesk", "After", 50), (stored.Name, stored.Description, stored.Rank));
        var auditEvent = await verify.AuditEvents.SingleAsync(e => e.Action == AuditActions.AdminUpdateRole);
        Assert.Equal((callerId, role.Id), (auditEvent.UserId, auditEvent.TargetEntityId));
        AssertMetadata(
            """{"role":"Helpdesk","previousName":"Support","rank":50,"previousRank":0,"authorityScope":"platform"}""",
            auditEvent);
    }

    [PostgresFact]
    public async Task DeleteRole_CommitAcknowledgementLost_ReportsTheDeletionWithOneAuditEvent()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var role = PlatformRole("Support", 0);
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "admin" });
            seed.Roles.Add(role);
            SeedPlatformCaller(seed, callerId, 200, AppPermissions.PlatformRoles.Manage);
        }

        // Without the receipt, the retry would report the role it deleted as not found
        var commitFailure = new FailFirstCommitAfterSuccessInterceptor();
        await using var context = database.CreateContext(commitFailure);
        var result = await CreateService(context).DeleteRoleAsync(role.Id, callerId);

        Assert.True(commitFailure.Fired);
        Assert.True(result.IsSuccess);
        await using var verify = database.CreateContext();
        Assert.False(await verify.Roles.AnyAsync(r => r.Id == role.Id));
        var auditEvent = await verify.AuditEvents.SingleAsync(e => e.Action == AuditActions.AdminDeleteRole);
        Assert.Equal((callerId, role.Id), (auditEvent.UserId, auditEvent.TargetEntityId));
        AssertMetadata("""{"role":"Support","authorityScope":"platform"}""", auditEvent);
    }

    [PostgresTheory]
    [InlineData("Create")]
    [InlineData("Update")]
    [InlineData("Delete")]
    public async Task RoleChange_RolledBackAtTheCommit_RetriesWithoutAReceiptAndCommitsOnce(string mutation)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var role = PlatformRole("Support", 0);
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "admin" });
            seed.Roles.Add(role);
            SeedPlatformCaller(seed, callerId, 200, AppPermissions.PlatformRoles.Manage);
        }

        // The first attempt staged its event and then really failed: no receipt was committed, so the retry
        // must apply the change again from the rolled-back rows instead of reporting the first attempt
        var droppedSave = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<AuditEvent>().Any(e => e.State == EntityState.Added),
            () => throw FailFirstCommitAfterSuccessInterceptor.CreateTransientException());
        await using var context = database.CreateContext(droppedSave);
        var service = CreateService(context);

        var result = mutation switch
        {
            "Create" => (Result)await service.CreateRoleAsync(new CreateRoleInput("Auditor", null, 0), callerId),
            "Update" => await service.UpdateRoleAsync(role.Id, new UpdateRoleInput("Helpdesk", "After", 50), callerId),
            _ => await service.DeleteRoleAsync(role.Id, callerId)
        };

        Assert.True(droppedSave.Ran);
        Assert.True(result.IsSuccess);
        await using var verify = database.CreateContext();
        var auditEvent = await verify.AuditEvents.SingleAsync(e => e.UserId == callerId);
        switch (mutation)
        {
            case "Create":
                var created = await verify.Roles.SingleAsync(r => r.Name == "Auditor");
                Assert.Equal((created.Id, AuditActions.AdminCreateRole, created.Id),
                    (((Result<Guid>)result).Value, auditEvent.Action, auditEvent.TargetEntityId));
                break;
            case "Update":
                var updated = await verify.Roles.SingleAsync(r => r.Id == role.Id);
                Assert.Equal(("Helpdesk", 50), (updated.Name, updated.Rank));
                Assert.Equal((AuditActions.AdminUpdateRole, role.Id), (auditEvent.Action, auditEvent.TargetEntityId));
                AssertMetadata(
                    """{"role":"Helpdesk","previousName":"Support","rank":50,"previousRank":0,"authorityScope":"platform"}""",
                    auditEvent);
                break;
            default:
                Assert.False(await verify.Roles.AnyAsync(r => r.Id == role.Id));
                Assert.Equal((AuditActions.AdminDeleteRole, role.Id), (auditEvent.Action, auditEvent.TargetEntityId));
                break;
        }
    }

    [PostgresTheory]
    [InlineData("Create")]
    [InlineData("Update")]
    [InlineData("Delete")]
    public async Task RoleChange_AuditEventFailsToSave_RollsBackTheChange(string mutation)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var role = PlatformRole("Support", 0);
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "admin" });
            seed.Roles.Add(role);
            SeedPlatformCaller(seed, callerId, 200, AppPermissions.PlatformRoles.Manage);
        }

        // The store has already saved the role change inside the attempt's transaction when the event's save fails
        var failingAudit = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<AuditEvent>().Any(e => e.State == EntityState.Added),
            () => throw new InvalidOperationException("simulated audit write failure"));
        await using var context = database.CreateContext(failingAudit);
        var service = CreateService(context);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => _ = mutation switch
        {
            "Create" => (Result)await service.CreateRoleAsync(new CreateRoleInput("Auditor", null, 0), callerId),
            "Update" => await service.UpdateRoleAsync(role.Id, new UpdateRoleInput("Helpdesk", "After", 50), callerId),
            _ => await service.DeleteRoleAsync(role.Id, callerId)
        });

        Assert.True(failingAudit.Ran);
        await using var verify = database.CreateContext();
        Assert.False(await verify.Roles.AnyAsync(r => r.Name == "Auditor"));
        var stored = await verify.Roles.SingleAsync(r => r.Id == role.Id);
        Assert.Equal(("Support", (string?)null, 0, role.ConcurrencyStamp),
            (stored.Name, stored.Description, stored.Rank, stored.ConcurrencyStamp));
        Assert.False(await verify.AuditEvents.AnyAsync());
    }

    /// <summary>
    /// Runs a role mutation while an administrative lock of the caller is in flight: a side transaction takes the
    /// caller's account row FOR UPDATE, records the lock and rewrites the row like <c>AdminService</c>, waits until
    /// the mutation is blocked at its caller gate, then commits.
    /// </summary>
    private static async Task<Result> LockCallerWhileWaitingAsync(IdentityPostgresDatabase database, Guid callerId,
        Func<MyProjectDbContext, Task<Result>> mutate)
    {
        await using var probe = database.CreateContext();
        var connectionString = probe.Database.GetConnectionString();
        await using var side = new MyProjectDbContext(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(connectionString).Options);
        await using var transaction = await side.Database.BeginTransactionAsync();
        await side.Database.ExecuteSqlAsync($"""SELECT 1 FROM auth."Users" WHERE "Id" = {callerId} FOR UPDATE""");
        AddAdministrativeLock(side, callerId);
        (await side.Users.SingleAsync(u => u.Id == callerId)).ConcurrencyStamp = Guid.NewGuid().ToString();
        await side.SaveChangesAsync();

        await using var context = database.CreateContext();
        var mutation = mutate(context);
        await using (var monitor = new NpgsqlConnection(connectionString))
        {
            await monitor.OpenAsync();
            await using var waiting = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'",
                monitor);
            for (var poll = 0; (long)(await waiting.ExecuteScalarAsync() ?? 0L) == 0; poll++)
            {
                Assert.True(poll < 200, "The mutation never waited at its caller gate.");
                Assert.False(mutation.IsCompleted, "The mutation finished without waiting at its caller gate.");
                await Task.Delay(25);
            }
        }

        await transaction.CommitAsync();
        return await mutation;
    }

    /// <summary>
    /// Tries to take the account row FOR UPDATE, as an administrative lock does, on its own connection with a
    /// short lock timeout.
    /// </summary>
    /// <returns>The lock timeout error, or <c>null</c> when the row was free.</returns>
    private static async Task<PostgresException?> TryLockAccountRowAsync(IdentityPostgresDatabase database,
        Guid userId)
    {
        await using var probe = database.CreateContext();
        await using var connection = new NpgsqlConnection(probe.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(
            """SET LOCAL lock_timeout = '300ms'; SELECT 1 FROM auth."Users" WHERE "Id" = @id FOR UPDATE""",
            connection, transaction);
        command.Parameters.AddWithValue("id", userId);
        try
        {
            await command.ExecuteNonQueryAsync();
            return null;
        }
        catch (PostgresException ex)
        {
            return ex;
        }
    }

    /// <summary>
    /// Asserts an event's metadata as JSON: the column is <c>jsonb</c>, which keeps the values but not the key order
    /// or spacing of the serialized text.
    /// </summary>
    private static void AssertMetadata(string expected, AuditEvent auditEvent)
        => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(auditEvent.Metadata ?? "null")),
            auditEvent.Metadata);

    /// <summary>Stages an administrative lock of the user with the audit receipt it references.</summary>
    private static void AddAdministrativeLock(MyProjectDbContext context, Guid userId)
    {
        var receiptId = Guid.NewGuid();
        context.AuditEvents.Add(new AuditEvent
        {
            Id = receiptId,
            Action = AuditActions.AdminLockUser,
            TargetEntityType = AuditTargetTypes.User,
            TargetEntityId = userId,
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        });
        context.Add(new AdministrativeLock { UserId = userId, LockId = receiptId });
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
        string permission, HybridCache? cache = null)
        => await CreateService(context, cache).SetRolePermissionsAsync(roleId,
            new SetRolePermissionsInput([permission], ExpectedPermissions: []), callerId);

    private static RoleManagementService CreateService(MyProjectDbContext context, HybridCache? cache = null,
        IRoleValidator<ApplicationRole>? validator = null)
    {
        var manager = new RoleManager<ApplicationRole>(
            new RoleStore<ApplicationRole, MyProjectDbContext, Guid>(context),
            [validator ?? new RoleValidator<ApplicationRole>()], new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(), NullLogger<RoleManager<ApplicationRole>>.Instance);
        var resolver = new RoleAuthorityResolver(context);
        return new RoleManagementService(manager, context, cache ?? Substitute.For<HybridCache>(),
            resolver, TimeProvider.System, NullLogger<RoleManagementService>.Instance);
    }

    /// <summary>How the caller loses authority over a permission change between two attempts.</summary>
    public enum AuthorityLoss
    {
        /// <summary>The target role is raised to the caller's rank.</summary>
        TargetRaised,

        /// <summary>The caller loses a permission the change grants.</summary>
        GrantRevoked,

        /// <summary>The caller loses <c>platform.roles.manage</c>.</summary>
        RolesManageRevoked
    }

    /// <summary>A role validator that refuses every role, as a duplicate name found by the validator would.</summary>
    private sealed class RefusingRoleValidator : IRoleValidator<ApplicationRole>
    {
        public Task<IdentityResult> ValidateAsync(RoleManager<ApplicationRole> manager, ApplicationRole role)
            => Task.FromResult(IdentityResult.Failed(new IdentityError { Code = "Refused" }));
    }
}
