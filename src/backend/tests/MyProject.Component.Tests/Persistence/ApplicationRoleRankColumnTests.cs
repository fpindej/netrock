using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// Pins the PostgreSQL shape of the <c>auth.Roles.Rank</c> column: every role's rank is read from
/// it, so a role written without one must get the rank that carries no hierarchy authority. The
/// InMemory provider cannot show any of this, so these tests build the Npgsql model without
/// connecting.
/// </summary>
public class ApplicationRoleRankColumnTests
{
    private const string ConnectionString = "Host=localhost;Database=model_only;Username=test;Password=test";

    [Fact]
    public void RankColumn_IsRequiredDefaultsToZeroAndDocumentsItsRange()
    {
        using var context = new MyProjectDbContext(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(ConnectionString)
            .Options);

        var column = context.GetService<IDesignTimeModel>().Model.GetRelationalModel()
            .FindTable("Roles", "auth")?.FindColumn(nameof(ApplicationRole.Rank));

        Assert.NotNull(column);
        Assert.False(column.IsNullable);
        Assert.Equal("integer", column.StoreType);
        Assert.Equal(0, column.DefaultValue);
        Assert.Contains("custom (tenant) roles default to 0", column.Comment);
        Assert.Contains("below every platform role's rank", column.Comment);
    }
}
