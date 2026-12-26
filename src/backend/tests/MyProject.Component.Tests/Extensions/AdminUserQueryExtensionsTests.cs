using Microsoft.EntityFrameworkCore;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Admin.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Extensions;

public class AdminUserQueryExtensionsTests : IDisposable
{
    private readonly MyProjectDbContext _dbContext = TestDbContextFactory.Create();

    public void Dispose() => _dbContext.Dispose();

    private async Task SeedAsync(params (string Email, string FirstName, string LastName)[] users)
    {
        foreach (var (email, firstName, lastName) in users)
        {
            _dbContext.Users.Add(new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = email,
                NormalizedUserName = email.ToUpperInvariant(),
                Email = email,
                FirstName = firstName,
                LastName = lastName
            });
        }

        await _dbContext.SaveChangesAsync();
    }

    private Task<List<ApplicationUser>> SearchAsync(string? search, bool canViewPii) =>
        _dbContext.Users.AsNoTracking()
            .MatchingAdminSearch(search, canViewPii)
            .OrderedForAdminList(canViewPii)
            .ToListAsync();

    [Theory]
    [InlineData("ceo@corp.com")]
    [InlineData("CEO@corp.com")]
    [InlineData("@corp.com")]
    [InlineData("corp")]
    public async Task MatchingAdminSearch_WithoutPii_DoesNotMatchEmail(string search)
    {
        await SeedAsync(("ceo@corp.com", "Jane", "Smith"));

        var result = await SearchAsync(search, canViewPii: false);

        Assert.Empty(result);
    }

    [Theory]
    [InlineData("ceo@corp.com")]
    [InlineData("CEO@corp.com")]
    [InlineData("@corp.com")]
    public async Task MatchingAdminSearch_WithPii_MatchesEmail(string search)
    {
        await SeedAsync(("ceo@corp.com", "Jane", "Smith"), ("other@else.com", "Bob", "Jones"));

        var result = await SearchAsync(search, canViewPii: true);

        Assert.Equal("ceo@corp.com", Assert.Single(result).UserName);
    }

    [Theory]
    [InlineData("jane", false)]
    [InlineData("SMITH", false)]
    [InlineData("jane", true)]
    [InlineData("SMITH", true)]
    public async Task MatchingAdminSearch_MatchesNamesInBothModes(string search, bool canViewPii)
    {
        await SeedAsync(("ceo@corp.com", "Jane", "Smith"), ("other@else.com", "Bob", "Jones"));

        var result = await SearchAsync(search, canViewPii);

        Assert.Equal("Smith", Assert.Single(result).LastName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task MatchingAdminSearch_BlankTerm_ReturnsEveryone(string? search)
    {
        await SeedAsync(("ceo@corp.com", "Jane", "Smith"), ("other@else.com", "Bob", "Jones"));

        var result = await SearchAsync(search, canViewPii: false);

        Assert.Equal(2, result.Count);
    }

    [Fact]
    public async Task OrderedForAdminList_WithoutPii_OrdersByLastNameThenFirstName()
    {
        await SeedAsync(
            ("anna@test.com", "Anna", "Zeman"),
            ("boris@test.com", "Boris", "Adams"),
            ("cecil@test.com", "Cecil", "Moore"),
            ("dana@test.com", "Adela", "Moore"));

        var result = await SearchAsync(null, canViewPii: false);

        Assert.Equal(
            ["boris@test.com", "dana@test.com", "cecil@test.com", "anna@test.com"],
            result.Select(u => u.UserName));
    }

    [Fact]
    public async Task OrderedForAdminList_WithoutPii_SortsMissingNamesLast()
    {
        _dbContext.Users.AddRange(
            new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "a-noname@test.com",
                NormalizedUserName = "A-NONAME@TEST.COM"
            },
            new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "b-nofirst@test.com",
                NormalizedUserName = "B-NOFIRST@TEST.COM",
                LastName = "Adams"
            },
            new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "c-full@test.com",
                NormalizedUserName = "C-FULL@TEST.COM",
                FirstName = "Zoe",
                LastName = "Adams"
            },
            new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "d-full@test.com",
                NormalizedUserName = "D-FULL@TEST.COM",
                FirstName = "Bob",
                LastName = "Zeman"
            });
        await _dbContext.SaveChangesAsync();

        var result = await SearchAsync(null, canViewPii: false);

        Assert.Equal(
            ["c-full@test.com", "b-nofirst@test.com", "d-full@test.com", "a-noname@test.com"],
            result.Select(u => u.UserName));
    }

    [Fact]
    public async Task OrderedForAdminList_WithPii_BreaksTiesForMissingUserNamesById()
    {
        var first = new ApplicationUser { Id = Guid.Parse("00000000-0000-0000-0000-000000000001") };
        var second = new ApplicationUser { Id = Guid.Parse("00000000-0000-0000-0000-000000000002") };
        _dbContext.Users.AddRange(second, first);
        await _dbContext.SaveChangesAsync();

        var result = await SearchAsync(null, canViewPii: true);

        Assert.Equal([first.Id, second.Id], result.Select(u => u.Id));
    }

    [Fact]
    public async Task OrderedForAdminList_WithPii_OrdersByUserName()
    {
        await SeedAsync(
            ("cecil@test.com", "Cecil", "Moore"),
            ("anna@test.com", "Anna", "Zeman"),
            ("boris@test.com", "Boris", "Adams"));

        var result = await SearchAsync(null, canViewPii: true);

        Assert.Equal(["anna@test.com", "boris@test.com", "cecil@test.com"], result.Select(u => u.UserName));
    }
}
