using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Email;
using MyProject.Application.Features.FileStorage;
using MyProject.Application.Identity.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Admin.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Email.Options;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// The race between assigning a custom role and re-ranking it, run through the real Identity
/// stores. Two contexts on one InMemory store stand in for two concurrent requests. The assignment
/// writes the role's concurrency stamp together with the new holder, so whichever save comes
/// second fails on the stamp it read instead of leaving an unverified user holding a ranked role,
/// or a verified user holding a role raised to or above the assigning caller's rank.
/// </summary>
public class AssignRoleReRankRaceTests : IDisposable
{
    private const string RoleName = "Support";

    private readonly InMemoryDatabaseRoot _databaseRoot = new();
    private readonly string _databaseName = Guid.NewGuid().ToString();
    private readonly MyProjectDbContext _assignContext;
    private readonly MyProjectDbContext _reRankContext;
    private readonly Guid _callerId = Guid.NewGuid();
    private readonly Guid _targetId = Guid.NewGuid();
    private readonly Guid _verifiedTargetId = Guid.NewGuid();
    private readonly Guid _roleId;

    public AssignRoleReRankRaceTests()
    {
        _assignContext = TestDbContextFactory.Create(_databaseName, _databaseRoot);
        _reRankContext = TestDbContextFactory.Create(_databaseName, _databaseRoot);

        TestRoles.SeedAssigned(_assignContext, _callerId, AppRoles.Admin);
        var role = TestRoles.Create(RoleName);
        _roleId = role.Id;
        _assignContext.Roles.Add(role);
        _assignContext.Users.Add(new ApplicationUser
        {
            Id = _targetId,
            UserName = "user@test.com",
            NormalizedUserName = "USER@TEST.COM",
            SecurityStamp = Guid.NewGuid().ToString(),
            EmailConfirmed = false
        });
        _assignContext.Users.Add(new ApplicationUser
        {
            Id = _verifiedTargetId,
            UserName = "verified@test.com",
            NormalizedUserName = "VERIFIED@TEST.COM",
            SecurityStamp = Guid.NewGuid().ToString(),
            EmailConfirmed = true
        });
        _assignContext.SaveChanges();
        _assignContext.ChangeTracker.Clear();
    }

    public void Dispose()
    {
        _assignContext.Dispose();
        _reRankContext.Dispose();
    }

    [Fact]
    public async Task ReRankLoadedBeforeTheAssignment_FailsOnTheRoleStamp()
    {
        // The re-rank read the role (and found no unverified holder) before the assignment saved
        var reRankRoles = CreateRoleManager(_reRankContext);
        var staleRole = await reRankRoles.FindByIdAsync(_roleId.ToString());
        Assert.NotNull(staleRole);

        var assignResult = await CreateAdminService(_assignContext)
            .AssignRoleAsync(_callerId, _targetId, new AssignRoleInput(RoleName));
        Assert.True(assignResult.IsSuccess);

        staleRole.Rank = 150;
        var reRankResult = await reRankRoles.UpdateAsync(staleRole);

        Assert.False(reRankResult.Succeeded);
        Assert.Contains(reRankResult.Errors, e => e.Code == nameof(IdentityErrorDescriber.ConcurrencyFailure));
        Assert.Equal(0, await StoredRankAsync());
    }

    [Fact]
    public async Task AssignmentLoadedBeforeTheReRank_FailsOnTheRoleStamp()
    {
        // The assignment read the role while it was still unranked, then the re-rank saved
        var assignRoles = CreateRoleManager(_assignContext);
        var staleRole = await assignRoles.FindByNameAsync(RoleName);
        Assert.NotNull(staleRole);

        var reRankRoles = CreateRoleManager(_reRankContext);
        var role = await reRankRoles.FindByIdAsync(_roleId.ToString());
        Assert.NotNull(role);
        role.Rank = 150;
        Assert.True((await reRankRoles.UpdateAsync(role)).Succeeded);

        var assignResult = await CreateAdminService(_assignContext, assignRoles)
            .AssignRoleAsync(_callerId, _targetId, new AssignRoleInput(RoleName));

        Assert.Equal(ErrorMessages.Admin.RoleAssignFailed, assignResult.Error);
    }

    [Fact]
    public async Task VerifiedTarget_ReRankLoadedBeforeTheAssignment_FailsOnTheRoleStamp()
    {
        // The re-rank read the role before the assignment, checked at rank 0, saved
        var reRankRoles = CreateRoleManager(_reRankContext);
        var staleRole = await reRankRoles.FindByIdAsync(_roleId.ToString());
        Assert.NotNull(staleRole);

        var assignResult = await CreateAdminService(_assignContext)
            .AssignRoleAsync(_callerId, _verifiedTargetId, new AssignRoleInput(RoleName));
        Assert.True(assignResult.IsSuccess);

        // Raised to the caller's own rank, which the assignment could no longer have passed
        staleRole.Rank = 200;
        var reRankResult = await reRankRoles.UpdateAsync(staleRole);

        Assert.False(reRankResult.Succeeded);
        Assert.Contains(reRankResult.Errors, e => e.Code == nameof(IdentityErrorDescriber.ConcurrencyFailure));
        Assert.Equal(0, await StoredRankAsync());
    }

    [Fact]
    public async Task VerifiedTarget_AssignmentLoadedBeforeTheReRank_FailsOnTheRoleStamp()
    {
        // The assignment read the role at rank 0, then a re-rank to the caller's own rank saved
        var assignRoles = CreateRoleManager(_assignContext);
        var staleRole = await assignRoles.FindByNameAsync(RoleName);
        Assert.NotNull(staleRole);

        var reRankRoles = CreateRoleManager(_reRankContext);
        var role = await reRankRoles.FindByIdAsync(_roleId.ToString());
        Assert.NotNull(role);
        role.Rank = 200;
        Assert.True((await reRankRoles.UpdateAsync(role)).Succeeded);

        var assignResult = await CreateAdminService(_assignContext, assignRoles)
            .AssignRoleAsync(_callerId, _verifiedTargetId, new AssignRoleInput(RoleName));

        Assert.Equal(ErrorMessages.Admin.RoleAssignFailed, assignResult.Error);
    }

    private async Task<int> StoredRankAsync()
    {
        await using var context = TestDbContextFactory.Create(_databaseName, _databaseRoot);
        return await context.Roles.Where(r => r.Id == _roleId).Select(r => r.Rank).SingleAsync();
    }

    private static RoleManager<ApplicationRole> CreateRoleManager(MyProjectDbContext context) => new(
        new RoleStore<ApplicationRole, MyProjectDbContext, Guid>(context),
        [new RoleValidator<ApplicationRole>()],
        new UpperInvariantLookupNormalizer(),
        new IdentityErrorDescriber(),
        NullLogger<RoleManager<ApplicationRole>>.Instance);

    private static UserManager<ApplicationUser> CreateUserManager(MyProjectDbContext context) => new(
        new UserStore<ApplicationUser, ApplicationRole, MyProjectDbContext, Guid>(context),
        Options.Create(new IdentityOptions()), new PasswordHasher<ApplicationUser>(),
        [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(),
        Substitute.For<IServiceProvider>(), NullLogger<UserManager<ApplicationUser>>.Instance);

    /// <summary>
    /// Creates the admin service over real Identity managers on <paramref name="context"/>, the
    /// role manager shared with the test when given, so a role it already tracks stays stale.
    /// </summary>
    private static AdminService CreateAdminService(MyProjectDbContext context,
        RoleManager<ApplicationRole>? roleManager = null)
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
        var authOptions = Options.Create(new AuthenticationOptions
        {
            Jwt = new AuthenticationOptions.JwtOptions
            {
                Key = "ThisIsATestSigningKeyThatIsAtLeast64CharactersLongForTestFixtures!",
                Issuer = "test-issuer",
                Audience = "test-audience"
            }
        });

        return new AdminService(
            CreateUserManager(context), roleManager ?? CreateRoleManager(context), context,
            Substitute.For<HybridCache>(), timeProvider, Substitute.For<ITemplatedEmailSender>(),
            new EmailTokenService(context, timeProvider, authOptions), Substitute.For<IAuditService>(),
            new PermissionEscalationGuard(new RoleAuthorityResolver(context), new TenantContext()),
            new RoleAuthorityResolver(context), new TenantContext(),
            new PlatformOperatorGuard(context),
            Substitute.For<IFileStorageService>(), authOptions,
            Options.Create(new EmailOptions { FrontendBaseUrl = "https://example.com" }),
            Substitute.For<ILogger<AdminService>>());
    }
}
