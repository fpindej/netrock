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
using MyProject.Infrastructure.Tenancy;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

public class RoleManagementServicePostgresTests
{
    [PostgresFact]
    public async Task SetPermissions_OverlappingReplacementsOfEmptyRole_OnlyWinnerGrantsPersist()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var callerId = Guid.NewGuid();
        var role = TestRoles.Create("CustomRole");
        await using (var seed = database.CreateContext())
        {
            seed.Users.Add(new ApplicationUser { Id = callerId, UserName = "admin" });
            seed.Roles.Add(role);
            TestRoles.SeedAssigned(seed, callerId, AppRoles.Admin, AppPermissions.Users.View, AppPermissions.Users.Manage);
        }

        // Both writers pass the empty-grants check before either saves. There are no old
        // claims to delete, so the role stamp must detect the competing commit.
        var competingWrite = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<IdentityRoleClaim<Guid>>()
                .Any(e => e.State == EntityState.Added && e.Entity.RoleId == role.Id),
            async () =>
            {
                await using var winner = database.CreateContext();
                var result = await ReplaceAsync(winner, role.Id, callerId, AppPermissions.Users.View);
                Assert.True(result.IsSuccess);
            });

        await using var loser = database.CreateContext(competingWrite);
        var conflict = await ReplaceAsync(loser, role.Id, callerId, AppPermissions.Users.Manage);

        Assert.True(competingWrite.Ran);
        Assert.Equal(ErrorMessages.Roles.PermissionsUpdateConflict, conflict.Error);
        await using var verify = database.CreateContext();
        var stored = await verify.Roles.SingleAsync(r => r.Id == role.Id);
        Assert.NotEqual(role.ConcurrencyStamp, stored.ConcurrencyStamp);
        var grants = await verify.RoleClaims
            .Where(c => c.RoleId == role.Id && c.ClaimType == AppPermissions.ClaimType)
            .Select(c => c.ClaimValue).ToListAsync();
        Assert.Equal([AppPermissions.Users.View], grants);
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
        var role = TestRoles.Create("CustomRole");
        ApplicationRole admin;
        await using (var seed = database.CreateContext())
        {
            seed.Users.AddRange(holder, new ApplicationUser { Id = callerId, UserName = "admin" });
            seed.Roles.Add(role);
            seed.UserRoles.Add(new IdentityUserRole<Guid> { RoleId = role.Id, UserId = holder.Id });
            admin = TestRoles.SeedAssigned(seed, callerId, AppRoles.Admin, AppPermissions.Roles.Manage, AppPermissions.Users.View);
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
                        && c.ClaimValue == AppPermissions.Users.View);
                    other.RoleClaims.Remove(grant);
                }

                await other.SaveChangesAsync();
            });

        var cache = Substitute.For<HybridCache>();
        var audit = Substitute.For<IAuditService>();
        await using var context = database.CreateContext(competingWrite);
        var refused = await ReplaceAsync(context, role.Id, callerId, AppPermissions.Users.View, cache, audit);

        Assert.True(competingWrite.Ran);
        Assert.Equal(raiseTarget ? ErrorMessages.Roles.RankInsufficient : ErrorMessages.Roles.CannotGrantUnheldPermission,
            refused.Error);
        Assert.Empty(audit.ReceivedCalls());
        Assert.Empty(cache.ReceivedCalls());
        await using var verify = database.CreateContext();
        Assert.False(await verify.RoleClaims.AnyAsync(c => c.RoleId == role.Id));
        Assert.Equal(holder.SecurityStamp, (await verify.Users.SingleAsync(u => u.Id == holder.Id)).SecurityStamp);
    }

    private static async Task<Result> ReplaceAsync(MyProjectDbContext context, Guid roleId, Guid callerId,
        string permission, HybridCache? cache = null, IAuditService? audit = null)
    {
        using var manager = new RoleManager<ApplicationRole>(
            new RoleStore<ApplicationRole, MyProjectDbContext, Guid>(context),
            [new RoleValidator<ApplicationRole>()], new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(), NullLogger<RoleManager<ApplicationRole>>.Instance);
        var resolver = new RoleAuthorityResolver(context);
        var tenant = new TenantContext();
        var service = new RoleManagementService(manager, context, cache ?? Substitute.For<HybridCache>(),
            audit ?? Substitute.For<IAuditService>(), new PermissionEscalationGuard(resolver, tenant),
            resolver, tenant, NullLogger<RoleManagementService>.Instance);
        return await service.SetRolePermissionsAsync(roleId,
            new SetRolePermissionsInput([permission], ExpectedPermissions: []), callerId);
    }
}
