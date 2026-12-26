using Microsoft.EntityFrameworkCore;
using MyProject.Component.Tests.Fixtures;

namespace MyProject.Component.Tests.Persistence;

/// <summary>Exercise the actual schema path used by the template or the initialized application.</summary>
public sealed class PostgresSchemaTests
{
    [PostgresFact]
    public async Task CurrentSchema_HasNoPendingMigrationsOrModelDrift()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var migrations = context.Database.GetMigrations().ToArray();
        Assert.Equal(migrations, await context.Database.GetAppliedMigrationsAsync());
        Assert.False(migrations.Length > 0 && context.Database.HasPendingModelChanges(),
            "The EF model differs from the generated migration snapshot.");
        Assert.True(await context.Roles.AnyAsync(role => role.Id == database.UserRoleId));
    }
}
