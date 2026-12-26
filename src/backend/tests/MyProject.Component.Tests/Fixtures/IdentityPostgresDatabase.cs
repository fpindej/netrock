using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Fixtures;

internal sealed class IdentityPostgresDatabase : IAsyncDisposable
{
    private readonly PostgresTestDatabase _database;

    private IdentityPostgresDatabase(PostgresTestDatabase database, Guid userRoleId)
    {
        _database = database;
        UserRoleId = userRoleId;
    }

    public Guid UserRoleId { get; }

    public static async Task<IdentityPostgresDatabase> CreateAsync()
    {
        var store = await PostgresTestDatabase.CreateAsync();
        var userRoleId = Guid.NewGuid();
        var database = new IdentityPostgresDatabase(store, userRoleId);
        try
        {
            await using var context = database.CreateContext();
            if (context.Database.GetMigrations().Any())
            {
                await context.Database.MigrateAsync();
            }
            else
            {
                if (Environment.GetEnvironmentVariable("TEST_REQUIRE_MIGRATIONS") == "1")
                {
                    throw new InvalidOperationException("The initialized application must contain EF migrations.");
                }
                await context.Database.EnsureCreatedAsync();
            }

            context.Roles.Add(new ApplicationRole
            {
                Id = userRoleId,
                Name = AppRoles.User,
                NormalizedName = AppRoles.User.ToUpperInvariant(),
                IsSystem = true,
                Rank = 100
            });
            await context.SaveChangesAsync();

            return database;
        }
        catch
        {
            await store.DisposeAsync();
            throw;
        }
    }

    public MyProjectDbContext CreateContext(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(_database.ConnectionString, npgsqlOptions => npgsqlOptions.EnableRetryOnFailure())
            .AddInterceptors(interceptors)
            .Options);

    public ValueTask DisposeAsync() => _database.DisposeAsync();
}
