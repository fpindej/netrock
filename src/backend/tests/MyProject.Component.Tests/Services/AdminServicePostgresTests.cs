using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Email;
using MyProject.Application.Features.Email.Models;
using MyProject.Application.Features.FileStorage;
using MyProject.Application.Identity;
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
using MyProject.Infrastructure.Persistence.Interceptors;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

public class AdminServicePostgresTests
{
    private const string OriginalStamp = "original-stamp";
    private const string Email = "admin-create-rollback@example.com";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly Guid _callerId = Guid.NewGuid();
    private readonly ITemplatedEmailSender _templatedEmailSender = Substitute.For<ITemplatedEmailSender>();
    private readonly IAuditService _auditService = Substitute.For<IAuditService>();
    private readonly RoleManager<ApplicationRole> _roleManager = IdentityMockHelpers.CreateMockRoleManager();

    [PostgresFact]
    public async Task GetUsers_DefaultOrder_PaginatesByUsernameBeforeMappingRoles()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var manager = new ScriptedUserManager(context);
        var sut = CreateService(manager, context);
        var users = Enumerable.Range(1, 5).Select(i => CreateStoredUser(Guid.NewGuid(), $"user{i}@example.com")).ToArray();
        context.Users.AddRange(users.Reverse());
        await context.SaveChangesAsync();

        var page = await sut.GetUsersAsync(2, 3, canViewPii: true);

        Assert.Equal(5, page.TotalCount);
        Assert.Equal(2, page.PageNumber);
        Assert.Equal(3, page.PageSize);
        Assert.Equal([users[3].Id, users[4].Id], page.Users.Select(u => u.Id));
    }

    [PostgresFact]
    public async Task GetUsers_Search_MatchesNamesButOnlyProbesEmailWithPiiAccess()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var manager = new ScriptedUserManager(context);
        var sut = CreateService(manager, context);
        var alice = CreateStoredUser(Guid.NewGuid(), "private@example.com");
        alice.FirstName = "Alice";
        context.Users.AddRange(alice, CreateStoredUser(Guid.NewGuid(), "bob@example.com"));
        await context.SaveChangesAsync();

        var byName = await sut.GetUsersAsync(1, 10, canViewPii: false, search: "aLiCe");
        Assert.Equal(alice.Id, Assert.Single(byName.Users).Id);
        var byEmail = await sut.GetUsersAsync(1, 10, canViewPii: true, search: "PRIVATE");
        Assert.Equal(alice.Id, Assert.Single(byEmail.Users).Id);
        var hidden = await sut.GetUsersAsync(1, 10, canViewPii: false, search: "PRIVATE");
        Assert.Equal(0, hidden.TotalCount);
        Assert.Empty(hidden.Users);
    }

    [PostgresFact]
    public async Task GetUsers_GroupsMultipleRolesPerUserAndIncludesUnassignedUsers()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var manager = new ScriptedUserManager(context);
        var sut = CreateService(manager, context);
        var assigned = CreateStoredUser(Guid.NewGuid(), "assigned@example.com");
        var unassigned = CreateStoredUser(Guid.NewGuid(), "unassigned@example.com");
        context.Users.AddRange(assigned, unassigned);
        var admin = TestRoles.Create(AppRoles.Admin);
        context.Roles.Add(admin);
        context.UserRoles.AddRange(
            new IdentityUserRole<Guid> { UserId = assigned.Id, RoleId = admin.Id },
            new IdentityUserRole<Guid> { UserId = assigned.Id, RoleId = database.UserRoleId });
        await context.SaveChangesAsync();

        var page = await sut.GetUsersAsync(1, 10, canViewPii: true);

        Assert.Equal(2, page.TotalCount);
        Assert.Equal([AppRoles.Admin, AppRoles.User], page.Users.Single(u => u.Id == assigned.Id).Roles.Order(StringComparer.Ordinal));
        Assert.Empty(page.Users.Single(u => u.Id == unassigned.Id).Roles);
    }

    [PostgresFact]
    public async Task GetUsers_LockoutEndsAtTheCurrentInstant()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var manager = new ScriptedUserManager(context);
        var sut = CreateService(manager, context);
        var locked = CreateStoredUser(Guid.NewGuid(), "locked@example.com");
        locked.LockoutEnabled = true;
        locked.LockoutEnd = _clock.GetUtcNow().AddMinutes(1);
        context.Users.AddRange(locked, CreateStoredUser(Guid.NewGuid(), "active@example.com"));
        await context.SaveChangesAsync();

        var before = await sut.GetUsersAsync(1, 10, canViewPii: true);
        Assert.Equal(locked.Id, Assert.Single(before.Users, u => u.IsLockedOut).Id);

        _clock.Advance(TimeSpan.FromMinutes(1));
        var after = await sut.GetUsersAsync(1, 10, canViewPii: true);
        Assert.Equal(2, after.Users.Count);
        Assert.All(after.Users, u => Assert.False(u.IsLockedOut));
    }

    [PostgresFact]
    public async Task GetUsers_Newest_PagesAcrossUnknownDatesAndCountsOnlyPendingAccounts()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using (var seed = database.CreateContext())
        {
            seed.Users.AddRange(new ApplicationUser { UserName = "legacy" }, new ApplicationUser { UserName = "older" });
            await seed.SaveChangesAsync();
        }

        var clock = new FakeTimeProvider();
        await using var context = database.CreateContext(new AuditingInterceptor(Substitute.For<IUserContext>(), clock));
        using var manager = new ScriptedUserManager(context);
        var sut = CreateService(manager, context);
        var registered = new ApplicationUser { UserName = "registered" };
        context.Users.Add(registered);
        await context.SaveChangesAsync();
        clock.Advance(TimeSpan.FromDays(1));
        var invited = await sut.CreateUserAsync(_callerId, CreateInput());
        Assert.True(invited.IsSuccess);

        var distant = await sut.GetUsersAsync(1_073_741_825, 4, false, sort: AdminUserSort.Newest);
        Assert.Empty(distant.Users);
        Assert.Equal(4, distant.TotalCount);

        var first = await sut.GetUsersAsync(1, 3, false, sort: AdminUserSort.Newest);
        Assert.Equal(4, first.TotalCount);
        Assert.Equal(invited.Value, first.Users[0].Id);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, first.Users[0].CreatedAt);
        Assert.Equal(registered.Id, first.Users[1].Id);
        Assert.Null(first.Users[2].CreatedAt);
        var second = await sut.GetUsersAsync(2, 3, false, sort: AdminUserSort.Newest);
        Assert.NotEqual(first.Users[2].Id, Assert.Single(second.Users).Id);

        await context.EmailTokens.ExecuteDeleteAsync();
        var pending = await sut.GetUsersAsync(1, 1, false, pendingInvitationsOnly: true);
        Assert.Equal(invited.Value, Assert.Single(pending.Users).Id);
        Assert.Equal(1, pending.TotalCount);
        await context.Users.Where(u => u.Id == invited.Value).ExecuteDeleteAsync();
        Assert.Equal(0, (await sut.GetUsersAsync(1, 1, false, pendingInvitationsOnly: true)).TotalCount);
    }

    [PostgresFact]
    public async Task CreateUser_RoleAssignFails_RollsBackUserAndAllowsCreatingAgain()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        userManager.AfterAddToRole = () => Task.FromResult(IdentityResult.Failed(new IdentityError { Code = "RoleError" }));

        var failed = await sut.CreateUserAsync(_callerId, CreateInput());

        Assert.Equal(ErrorMessages.Admin.CreateUserFailed, failed.Error);
        Assert.Equal(ErrorType.Validation, failed.ErrorType);
        await AssertNothingCreatedAsync(database);

        userManager.AfterAddToRole = null;

        var retried = await sut.CreateUserAsync(_callerId, CreateInput());

        Assert.True(retried.IsSuccess);
        await AssertCreatedOnceAsync(database, retried.Value);
    }

    [PostgresFact]
    public async Task CreateUser_RoleAssignThrows_RollsBackUserAndAllowsCreatingAgain()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        userManager.AfterAddToRole = () => throw new InvalidOperationException("simulated role failure");

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.CreateUserAsync(_callerId, CreateInput()));
        await AssertNothingCreatedAsync(database);

        userManager.AfterAddToRole = null;

        var retried = await sut.CreateUserAsync(_callerId, CreateInput());

        Assert.True(retried.IsSuccess);
        await AssertCreatedOnceAsync(database, retried.Value);
    }

    [PostgresFact]
    public async Task CreateUser_TransientFailureBeforeCommit_RetriesWithANewUser()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        var attempts = 0;
        userManager.AfterAddToRole = () => ++attempts == 1
            ? throw FailFirstCommitAfterSuccessInterceptor.CreateTransientException()
            : Task.FromResult(IdentityResult.Success);

        var result = await sut.CreateUserAsync(_callerId, CreateInput());

        Assert.True(result.IsSuccess);
        Assert.Equal(2, attempts);
        await AssertCreatedOnceAsync(database, result.Value);
    }

    [PostgresFact]
    public async Task CreateUser_CommitSucceedsButReportsTransientFailure_CompletesOnce()
    {
        var commitFailure = new FailFirstCommitAfterSuccessInterceptor();
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext(commitFailure);
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        var result = await sut.CreateUserAsync(_callerId, CreateInput());

        Assert.True(commitFailure.Fired);
        Assert.True(result.IsSuccess);
        await AssertCreatedOnceAsync(database, result.Value);
    }

    [PostgresFact]
    public async Task CreateUser_InvitationTokenSaveThrows_StillAudits()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);
        await context.Database.ExecuteSqlRawAsync("DROP TABLE auth.\"EmailTokens\"");

        await Assert.ThrowsAsync<DbUpdateException>(() => sut.CreateUserAsync(_callerId, CreateInput()));

        await AssertAuditCountAsync(1);
    }

    [PostgresFact]
    public Task RemoveRole_CommitSucceedsButReportsTransientFailure_CompletesOnce() =>
        AssertRoleRemovalSurvivesAsync(lostAcknowledgement: true);

    [PostgresFact]
    public Task RemoveRole_RequestAbortedDuringCommit_CompletesOnce() =>
        AssertRoleRemovalSurvivesAsync(lostAcknowledgement: false);

    private async Task AssertRoleRemovalSurvivesAsync(bool lostAcknowledgement)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        using var interruption = new CommitInterruption(lostAcknowledgement);
        await using var context = database.CreateContext(interruption.Interceptors);
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);
        var target = await SeedCallerAndTargetAsync(database, context);
        interruption.Arm();

        var result = await sut.RemoveRoleAsync(_callerId, target.Id, AppRoles.User, interruption.RequestToken);

        Assert.True(result.IsSuccess);
        interruption.AssertHappened();
        await using var verify = database.CreateContext();
        Assert.False(await verify.UserRoles.AnyAsync(userRole => userRole.UserId == target.Id));
        var stored = await verify.Users.SingleAsync(user => user.Id == target.Id);
        Assert.NotEqual(OriginalStamp, stored.SecurityStamp);
        await AssertAuditCountAsync(1, AuditActions.AdminRemoveRole);
    }

    [PostgresFact]
    public Task DeleteUser_CommitSucceedsButReportsTransientFailure_CompletesOnce() =>
        AssertDeletionSurvivesAsync(lostAcknowledgement: true);

    [PostgresFact]
    public Task DeleteUser_RequestAbortedDuringCommit_CompletesOnce() =>
        AssertDeletionSurvivesAsync(lostAcknowledgement: false);

    private async Task AssertDeletionSurvivesAsync(bool lostAcknowledgement)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        using var interruption = new CommitInterruption(lostAcknowledgement);
        await using var context = database.CreateContext(interruption.Interceptors);
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);
        var target = await SeedCallerAndTargetAsync(database, context);
        interruption.Arm();

        var result = await sut.DeleteUserAsync(_callerId, target.Id, interruption.RequestToken);

        Assert.True(result.IsSuccess);
        interruption.AssertHappened();
        await using var verify = database.CreateContext();
        Assert.False(await verify.Users.AnyAsync(user => user.Id == target.Id));
        await AssertAuditCountAsync(1, AuditActions.AdminDeleteUser);
    }

    /// <summary>Stores an Admin caller and a target that holds the User role.</summary>
    private async Task<ApplicationUser> SeedCallerAndTargetAsync(IdentityPostgresDatabase database,
        MyProjectDbContext context)
    {
        var target = CreateStoredUser(Guid.NewGuid(), "target@example.com");
        context.Users.AddRange(CreateStoredUser(_callerId, "caller@example.com"), target);
        context.UserRoles.Add(new IdentityUserRole<Guid> { UserId = target.Id, RoleId = database.UserRoleId });
        await context.SaveChangesAsync();
        TestRoles.SeedAssigned(context, _callerId, AppRoles.Admin);
        _roleManager.FindByNameAsync(AppRoles.User).Returns(TestRoles.Create(AppRoles.User, database.UserRoleId));
        return target;
    }

    private static ApplicationUser CreateStoredUser(Guid id, string email) => new()
    {
        Id = id,
        UserName = email,
        NormalizedUserName = email.ToUpperInvariant(),
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        EmailConfirmed = true,
        SecurityStamp = OriginalStamp
    };

    private static CreateUserInput CreateInput() => new(Email, "Jane", "Doe");

    private AdminService CreateService(UserManager<ApplicationUser> userManager, MyProjectDbContext context)
    {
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
            userManager,
            _roleManager,
            context,
            Substitute.For<HybridCache>(),
            _clock,
            _templatedEmailSender,
            new EmailTokenService(context, _clock, authOptions),
            _auditService,
            new RoleAuthorityResolver(context),
            new TenantContext(),
            new PlatformOperatorGuard(context),
            Substitute.For<IFileStorageService>(),
            authOptions,
            Options.Create(new EmailOptions { FrontendBaseUrl = "https://test.example.com" }),
            Substitute.For<ILogger<AdminService>>());
    }

    private async Task AssertNothingCreatedAsync(IdentityPostgresDatabase database)
    {
        await using var verify = database.CreateContext();
        Assert.Empty(await verify.Users.ToListAsync());
        Assert.Empty(await verify.UserRoles.ToListAsync());
        Assert.Empty(await verify.EmailTokens.ToListAsync());
        await _templatedEmailSender.DidNotReceive().SendSafeAsync(
            Arg.Any<string>(), Arg.Any<InvitationModel>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await AssertAuditCountAsync(0);
    }

    private async Task AssertCreatedOnceAsync(IdentityPostgresDatabase database, Guid userId)
    {
        await using var verify = database.CreateContext();
        var user = Assert.Single(await verify.Users.ToListAsync());
        Assert.Equal(userId, user.Id);
        var userRole = Assert.Single(await verify.UserRoles.ToListAsync());
        Assert.Equal(userId, userRole.UserId);
        Assert.Equal(database.UserRoleId, userRole.RoleId);
        Assert.Equal(userId, Assert.Single(await verify.EmailTokens.ToListAsync()).UserId);
        await _templatedEmailSender.Received(1).SendSafeAsync(
            Arg.Any<string>(), Arg.Any<InvitationModel>(), Email, Arg.Any<CancellationToken>());
        await AssertAuditCountAsync(1);
    }

    private async Task AssertAuditCountAsync(int count, string action = AuditActions.AdminCreateUser) =>
        await _auditService.Received(count).LogAsync(
            action,
            userId: Arg.Any<Guid?>(),
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());
}
