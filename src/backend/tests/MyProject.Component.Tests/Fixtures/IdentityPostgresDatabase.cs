using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using Npgsql;

namespace MyProject.Component.Tests.Fixtures;

internal sealed class IdentityPostgresDatabase : IAsyncDisposable
{
    private readonly string _connectionString;

    private IdentityPostgresDatabase(string connectionString, Guid userRoleId)
    {
        _connectionString = connectionString;
        UserRoleId = userRoleId;
    }

    public Guid UserRoleId { get; }

    public static async Task<IdentityPostgresDatabase> CreateAsync()
    {
        var builder = new NpgsqlConnectionStringBuilder(PostgresFactAttribute.ConnectionString)
        {
            Database = $"identity_test_{Guid.NewGuid():N}"
        };
        var userRoleId = Guid.NewGuid();
        var database = new IdentityPostgresDatabase(builder.ConnectionString, userRoleId);

        await using var context = database.CreateContext();
        await context.Database.EnsureCreatedAsync();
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

    public MyProjectDbContext CreateContext(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(_connectionString, npgsqlOptions => npgsqlOptions.EnableRetryOnFailure())
            .AddInterceptors(interceptors)
            .Options);

    public async ValueTask DisposeAsync()
    {
        await using var context = CreateContext();
        await context.Database.EnsureDeletedAsync();
    }
}
