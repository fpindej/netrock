using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Identity.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Component.Tests.Extensions;

/// <summary>Exercises the PostgreSQL savepoint and transaction boundaries around holder rotation.</summary>
public class SecurityStampRotationPostgresTests
{
    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitRoleChange_ConcurrentSignIn_RetriesHolderAndCommitsOrRollsBackTogether(bool abort)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var holder = new ApplicationUser { Id = Guid.NewGuid(), UserName = "holder", SecurityStamp = "original" };
        var bystander = new ApplicationUser { Id = Guid.NewGuid(), UserName = "bystander", SecurityStamp = "untouched" };
        await using (var seed = database.CreateContext())
        {
            seed.Users.AddRange(holder, bystander);
            seed.UserRoles.Add(new IdentityUserRole<Guid> { RoleId = database.UserRoleId, UserId = holder.Id });
            await seed.SaveChangesAsync();
        }

        // Commit a failed sign-in through a second connection after the rotation read its holder.
        // The stale ConcurrencyStamp causes an actual zero-row UPDATE on the first attempt.
        var signIn = new RunOnceBeforeSaveInterceptor(
            db => db.ChangeTracker.Entries<ApplicationUser>().Any(e => e.State == EntityState.Modified),
            async () =>
            {
                await using var other = database.CreateContext();
                var user = await other.Users.SingleAsync(u => u.Id == holder.Id);
                user.AccessFailedCount++;
                user.ConcurrencyStamp = Guid.NewGuid().ToString();
                await other.SaveChangesAsync();
            });
        await using var context = database.CreateContext(signIn);
        var holderSaves = 0;
        context.SavingChanges += (_, _) =>
        {
            if (context.ChangeTracker.Entries<ApplicationUser>().Any(e => e.State == EntityState.Modified))
            {
                holderSaves++;
            }
        };
        var stages = 0;
        var change = context.CommitRoleChangeAsync(async () =>
        {
            stages++;
            context.RoleClaims.Add(new IdentityRoleClaim<Guid>
            {
                RoleId = database.UserRoleId,
                ClaimType = AppPermissions.ClaimType,
                ClaimValue = AppPermissions.Users.View
            });
            var rotated = await context.RotateRoleHolderStampsAsync(database.UserRoleId, CancellationToken.None);
            if (abort)
            {
                // Both updates have already run inside the transaction.
                throw new OperationCanceledException();
            }
            return rotated;
        }, CancellationToken.None);

        if (abort)
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => change);
            Assert.Empty(context.ChangeTracker.Entries());
        }
        else
        {
            Assert.Equal(holder.Id, Assert.Single(await change));
        }

        Assert.True(signIn.Ran);
        Assert.Equal(2, holderSaves);
        Assert.Equal(1, stages);
        await using var read = database.CreateContext();
        var claims = await read.RoleClaims.Where(c => c.RoleId == database.UserRoleId).ToListAsync();
        var stored = await read.Users.SingleAsync(u => u.Id == holder.Id);
        Assert.Equal(1, stored.AccessFailedCount);
        if (abort)
        {
            Assert.Empty(claims);
            Assert.Equal(holder.SecurityStamp, stored.SecurityStamp);
        }
        else
        {
            Assert.Equal(AppPermissions.Users.View, Assert.Single(claims).ClaimValue);
            Assert.Matches("^[A-Z2-7]{32}$", stored.SecurityStamp!);
        }
        Assert.Equal(bystander.SecurityStamp, (await read.Users.SingleAsync(u => u.Id == bystander.Id)).SecurityStamp);
    }
}
