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
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Email.Options;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Persistence.Interceptors;
using MyProject.Infrastructure.Tenancy.Directory;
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
        var admin = TestRoles.CreatePlatform(AppRoles.Admin);
        context.Roles.Add(admin);
        context.UserRoles.AddRange(
            new IdentityUserRole<Guid> { UserId = assigned.Id, RoleId = admin.Id },
            new IdentityUserRole<Guid> { UserId = assigned.Id, RoleId = database.UserRoleId });
        await context.SaveChangesAsync();

        var page = await sut.GetUsersAsync(1, 10, canViewPii: true);

        Assert.Equal(2, page.TotalCount);
        Assert.Equal([AppRoles.Admin], page.Users.Single(u => u.Id == assigned.Id).Roles.Order(StringComparer.Ordinal));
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
    public async Task GetUsers_OperatorRecoveryFlag_OnlyForAdministrativelyLockedOperators()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var manager = new ScriptedUserManager(context);
        var sut = CreateService(manager, context);
        // Unconfirmed and without ownership revocation: incomplete recovery evidence still needs operator recovery.
        var lockedOperator = CreateStoredUser(Guid.NewGuid(), "locked-operator@example.com");
        lockedOperator.EmailConfirmed = false;
        var throttledOperator = CreateStoredUser(Guid.NewGuid(), "throttled-operator@example.com");
        throttledOperator.LockoutEnabled = true;
        throttledOperator.LockoutEnd = _clock.GetUtcNow().AddMinutes(5);
        var lockedTenantGrantAll = CreateStoredUser(Guid.NewGuid(), "locked-tenant@example.com");
        var lockedUser = CreateStoredUser(Guid.NewGuid(), "locked-user@example.com");
        context.Users.AddRange(lockedOperator, throttledOperator, lockedTenantGrantAll, lockedUser);
        var operatorRole = TestRoles.CreatePlatform("Owner");
        operatorRole.Scope = RoleScope.Platform;
        operatorRole.GrantsAllPermissions = true;
        var tenantGrantAll = TestRoles.Create("Workspace owner");
        tenantGrantAll.GrantsAllPermissions = true;
        context.Roles.AddRange(operatorRole, tenantGrantAll);
        context.UserRoles.AddRange(
            new IdentityUserRole<Guid> { UserId = lockedOperator.Id, RoleId = operatorRole.Id },
            new IdentityUserRole<Guid> { UserId = lockedOperator.Id, RoleId = database.UserRoleId },
            new IdentityUserRole<Guid> { UserId = throttledOperator.Id, RoleId = operatorRole.Id },
            new IdentityUserRole<Guid> { UserId = lockedTenantGrantAll.Id, RoleId = tenantGrantAll.Id },
            new IdentityUserRole<Guid> { UserId = lockedUser.Id, RoleId = database.UserRoleId });
        foreach (var userId in new[] { lockedOperator.Id, lockedTenantGrantAll.Id, lockedUser.Id })
        {
            var lockId = Guid.NewGuid();
            context.AuditEvents.Add(new AuditEvent
            {
                Id = lockId,
                Action = AuditActions.AdminLockUser,
                TargetEntityId = userId,
                CreatedAt = _clock.GetUtcNow().UtcDateTime
            });
            context.Add(new AdministrativeLock { UserId = userId, LockId = lockId });
        }

        await context.SaveChangesAsync();

        var page = await sut.GetUsersAsync(1, 10, canViewPii: true);

        Assert.Equal(4, page.Users.Count);
        Assert.All(page.Users, u => Assert.True(u.IsLockedOut));
        Assert.Equal(lockedOperator.Id, Assert.Single(page.Users, u => u.RequiresOperatorRecovery).Id);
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
        TestRoles.SeedPlatformAssigned(context, registered.Id, AppRoles.Admin, AppPermissions.PlatformUsers.Manage);
        clock.Advance(TimeSpan.FromDays(1));
        var invited = await sut.CreateUserAsync(registered.Id, CreateInput());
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
    public async Task CreateUser_FailsAfterUserSaved_RollsBackUserAndAllowsCreatingAgain()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);
        await SeedCreatingCallerAsync(context);

        // Fail after Identity saved the user row, so only the rollback can remove it
        userManager.AfterCreate = () => Task.FromResult(IdentityResult.Failed(new IdentityError { Code = "CreateError" }));

        var failed = await sut.CreateUserAsync(_callerId, CreateInput());

        Assert.Equal(ErrorMessages.Admin.CreateUserFailed, failed.Error);
        Assert.Equal(ErrorType.Validation, failed.ErrorType);
        await AssertNothingCreatedAsync(database);

        userManager.AfterCreate = null;

        var retried = await sut.CreateUserAsync(_callerId, CreateInput());

        Assert.True(retried.IsSuccess);
        await AssertCreatedOnceAsync(database, retried.Value);
    }

    [PostgresFact]
    public async Task CreateUser_ThrowsAfterUserSaved_RollsBackUserAndAllowsCreatingAgain()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);
        await SeedCreatingCallerAsync(context);

        userManager.AfterCreate = () => throw new InvalidOperationException("simulated failure after create");

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.CreateUserAsync(_callerId, CreateInput()));
        await AssertNothingCreatedAsync(database);

        userManager.AfterCreate = null;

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
        await SeedCreatingCallerAsync(context);

        var attempts = 0;
        userManager.AfterCreate = () => ++attempts == 1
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
        await using (var seed = database.CreateContext())
        {
            await SeedCreatingCallerAsync(seed);
        }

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
        await SeedCreatingCallerAsync(context);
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
        await AssertSingleRoleReceiptAsync(verify, AuditActions.AdminRemoveRole, target.Id);
    }

    [PostgresFact]
    public Task AssignRole_CommitSucceedsButReportsTransientFailure_CompletesOnce() =>
        AssertRoleAssignmentSurvivesAsync(lostAcknowledgement: true);

    [PostgresFact]
    public Task AssignRole_RequestAbortedDuringCommit_CompletesOnce() =>
        AssertRoleAssignmentSurvivesAsync(lostAcknowledgement: false);

    private async Task AssertRoleAssignmentSurvivesAsync(bool lostAcknowledgement)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        using var interruption = new CommitInterruption(lostAcknowledgement);
        await using var context = database.CreateContext(interruption.Interceptors);
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);
        var target = await SeedCallerAndTargetAsync(database, context);
        var support = await SeedAssignableRoleAsync(context);
        var originalRoleStamp = support.ConcurrencyStamp;
        interruption.Arm();

        var result = await sut.AssignRoleByIdAsync(_callerId, target.Id, support.Id, interruption.RequestToken);

        Assert.True(result.IsSuccess);
        interruption.AssertHappened();
        await using var verify = database.CreateContext();
        Assert.True(await verify.UserRoles.AnyAsync(ur => ur.UserId == target.Id && ur.RoleId == support.Id));
        Assert.NotEqual(OriginalStamp, (await verify.Users.SingleAsync(user => user.Id == target.Id)).SecurityStamp);
        Assert.NotEqual(originalRoleStamp,
            await verify.Roles.Where(r => r.Id == support.Id).Select(r => r.ConcurrencyStamp).SingleAsync());
        await AssertSingleRoleReceiptAsync(verify, AuditActions.AdminAssignRole, target.Id);
    }

    [PostgresFact]
    public async Task RemoveRole_AnotherRequestRemovedAfterRollback_DoesNotClaimSuccess()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var setup = database.CreateContext();
        var target = await SeedCallerAndTargetAsync(database, setup);
        var interruption = new RollbackBeforeCommitInterceptor(async () =>
        {
            await using var other = database.CreateContext();
            Assert.Equal(1, await other.UserRoles.Where(ur => ur.UserId == target.Id).ExecuteDeleteAsync());
        });
        await using var context = database.CreateContext(interruption);
        using var userManager = new ScriptedUserManager(context);

        var result = await CreateService(userManager, context).RemoveRoleAsync(_callerId, target.Id, AppRoles.User);

        Assert.True(interruption.Fired);
        Assert.Equal(ErrorMessages.Admin.RoleNotAssigned, result.Error);
        await using var verify = database.CreateContext();
        Assert.Equal(OriginalStamp, (await verify.Users.SingleAsync(user => user.Id == target.Id)).SecurityStamp);
        Assert.Empty(await verify.AuditEvents.ToListAsync());
    }

    [PostgresFact]
    public async Task AssignRole_AnotherRequestAssignedAfterRollback_DoesNotClaimSuccess()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var setup = database.CreateContext();
        var target = await SeedCallerAndTargetAsync(database, setup);
        var support = await SeedAssignableRoleAsync(setup);
        var interruption = new RollbackBeforeCommitInterceptor(async () =>
        {
            await using var other = database.CreateContext();
            other.UserRoles.Add(new IdentityUserRole<Guid> { UserId = target.Id, RoleId = support.Id });
            await other.SaveChangesAsync();
        });
        await using var context = database.CreateContext(interruption);
        using var userManager = new ScriptedUserManager(context);

        var result = await CreateService(userManager, context).AssignRoleByIdAsync(_callerId, target.Id, support.Id);

        Assert.True(interruption.Fired);
        Assert.Equal(ErrorMessages.Admin.RoleAlreadyAssigned, result.Error);
        await using var verify = database.CreateContext();
        Assert.Equal(OriginalStamp, (await verify.Users.SingleAsync(user => user.Id == target.Id)).SecurityStamp);
        Assert.Empty(await verify.AuditEvents.ToListAsync());
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AssignRole_CallerLockedOrRevokedWhileWaiting_RejectsWithoutChanges(bool locked)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var target = await SeedCallerAndTargetAsync(database, context);
        var support = await SeedAssignableRoleAsync(context);

        // The shape of a concurrent administrative lock or permission change: it writes the caller's account row
        // (a new stamp) together with the lock or the revoked grant, and commits while the assignment waits
        await using var writer = await HoldCallerChangeAsync(database, locked);
        var assignment = CreateService(userManager, context).AssignRoleByIdAsync(_callerId, target.Id, support.Id);
        await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
        await writer.CommitAsync();
        var result = await assignment;

        Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await using var verify = database.CreateContext();
        Assert.False(await verify.UserRoles.AnyAsync(ur => ur.UserId == target.Id && ur.RoleId == support.Id));
        Assert.Equal(OriginalStamp, (await verify.Users.SingleAsync(user => user.Id == target.Id)).SecurityStamp);
        Assert.DoesNotContain(await verify.AuditEvents.Select(e => e.Action).ToListAsync(),
            action => action == AuditActions.AdminAssignRole);
    }

    [PostgresFact]
    public async Task RemoveRole_CallerLockedWhileWaitingForTheOperatorGate_RejectsAndKeepsAssignment()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var target = await SeedCallerAndTargetAsync(database, context);

        // An administrative lock holds the operator gate's table until it commits
        await using var writer = await HoldCallerChangeAsync(database, locked: true);
        var removal = CreateService(userManager, context).RemoveRoleAsync(_callerId, target.Id, AppRoles.User);
        await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
        await writer.CommitAsync();
        var result = await removal;

        Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await using var verify = database.CreateContext();
        Assert.True(await verify.UserRoles.AnyAsync(ur => ur.UserId == target.Id));
        Assert.Equal(OriginalStamp, (await verify.Users.SingleAsync(user => user.Id == target.Id)).SecurityStamp);
        Assert.DoesNotContain(await verify.AuditEvents.Select(e => e.Action).ToListAsync(),
            action => action == AuditActions.AdminRemoveRole);
    }

    [PostgresFact]
    public async Task RemoveRole_GrantRevokedBeforeRetry_RejectsAndKeepsAssignment()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var target = await SeedCallerAndTargetAsync(database, context);

        // A concurrent write to the target forces a serializable retry; the grant is revoked meanwhile
        await using var writer = await UncommittedWrite.HoldAsync(database, """
            UPDATE auth."Users" SET "AccessFailedCount" = 1 WHERE "Id" = @user
            """, ("user", target.Id));
        var removal = CreateService(userManager, context).RemoveRoleAsync(_callerId, target.Id, AppRoles.User);
        await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
        await using (var editor = database.CreateContext())
        {
            Assert.Equal(1, await editor.RoleClaims
                .Where(c => c.ClaimValue == AppPermissions.PlatformUsers.AssignRoles).ExecuteDeleteAsync());
        }
        await writer.CommitAsync();
        var result = await removal;

        Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await using var verify = database.CreateContext();
        Assert.True(await verify.UserRoles.AnyAsync(ur => ur.UserId == target.Id));
        Assert.Equal(OriginalStamp, (await verify.Users.SingleAsync(user => user.Id == target.Id)).SecurityStamp);
        Assert.Empty(await verify.AuditEvents.ToListAsync());
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateUser_CallerLockedOrRevokedWhileWaiting_RejectsWithoutCreating(bool locked)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        await SeedCreatingCallerAsync(context);

        await using var writer = await HoldCallerChangeAsync(database, locked, AppPermissions.PlatformUsers.Manage);
        var creation = CreateService(userManager, context).CreateUserAsync(_callerId, CreateInput());
        await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
        await writer.CommitAsync();
        var result = await creation;

        Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await AssertNothingCreatedAsync(database);
    }

    [PostgresFact]
    public async Task CreateUser_GrantRevokedBeforeRetry_RejectsWithoutCreating()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        await SeedCreatingCallerAsync(context);

        // The first attempt fails transiently after saving the account; the grant is revoked before the retry
        var attempts = 0;
        userManager.AfterCreate = async () =>
        {
            if (++attempts > 1)
            {
                return IdentityResult.Success;
            }

            await using (var editor = database.CreateContext())
            {
                Assert.Equal(1, await editor.RoleClaims
                    .Where(c => c.ClaimValue == AppPermissions.PlatformUsers.Manage).ExecuteDeleteAsync());
            }

            throw FailFirstCommitAfterSuccessInterceptor.CreateTransientException();
        };

        var result = await CreateService(userManager, context).CreateUserAsync(_callerId, CreateInput());

        Assert.Equal(1, attempts);
        Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await AssertNothingCreatedAsync(database);
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifyEmail_CallerLockedOrRevokedWhileWaiting_RejectsWithoutConfirming(bool locked)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var target = await SeedCallerAndTargetAsync(database, context);
        await context.Users.Where(u => u.Id == target.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.EmailConfirmed, false));

        await using var writer = await HoldCallerChangeAsync(database, locked, AppPermissions.PlatformUsers.Manage);
        var verification = CreateService(userManager, context).VerifyEmailAsync(_callerId, target.Id);
        await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
        await writer.CommitAsync();
        var result = await verification;

        Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await using var verify = database.CreateContext();
        Assert.False((await verify.Users.SingleAsync(u => u.Id == target.Id)).EmailConfirmed);
        Assert.DoesNotContain(await verify.AuditEvents.Select(e => e.Action).ToListAsync(),
            action => action == AuditActions.AdminVerifyEmail);
    }

    [PostgresFact]
    public Task VerifyEmail_CommitSucceedsButReportsTransientFailure_CompletesOnce() =>
        AssertEmailVerificationSurvivesAsync(lostAcknowledgement: true);

    [PostgresFact]
    public Task VerifyEmail_RequestAbortedDuringCommit_CompletesOnce() =>
        AssertEmailVerificationSurvivesAsync(lostAcknowledgement: false);

    private async Task AssertEmailVerificationSurvivesAsync(bool lostAcknowledgement)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        using var interruption = new CommitInterruption(lostAcknowledgement);
        await using var context = database.CreateContext(interruption.Interceptors);
        using var userManager = new ScriptedUserManager(context);
        var target = await SeedCallerAndTargetAsync(database, context);
        await context.Users.Where(u => u.Id == target.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.EmailConfirmed, false));
        userManager.RegisterTokenProvider(TokenOptions.DefaultProvider, new ConfirmTokenProvider());
        interruption.Arm();

        var result = await CreateService(userManager, context)
            .VerifyEmailAsync(_callerId, target.Id, interruption.RequestToken);

        Assert.True(result.IsSuccess);
        interruption.AssertHappened();
        await using var verify = database.CreateContext();
        Assert.True((await verify.Users.SingleAsync(u => u.Id == target.Id)).EmailConfirmed);
        await AssertSingleAccountReceiptAsync(verify, AuditActions.AdminVerifyEmail, target.Id);
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendPasswordReset_CallerLockedOrRevokedWhileWaiting_RejectsWithoutTokenOrEmail(bool locked)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var target = await SeedCallerAndTargetAsync(database, context);

        await using var writer = await HoldCallerChangeAsync(database, locked, AppPermissions.PlatformUsers.Manage);
        var reset = CreateService(userManager, context).SendPasswordResetAsync(_callerId, target.Id);
        await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
        await writer.CommitAsync();
        var result = await reset;

        Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await using var verify = database.CreateContext();
        Assert.Empty(await verify.EmailTokens.ToListAsync());
        await _templatedEmailSender.DidNotReceiveWithAnyArgs()
            .SendSafeAsync<AdminResetPasswordModel>(default!, default!, default!, default);
        await AssertAuditCountAsync(0, AuditActions.AdminSendPasswordReset);
    }

    [PostgresFact]
    public async Task SendPasswordReset_CommitSucceedsButReportsTransientFailure_StoresAndSendsOneToken()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        using var interruption = new CommitInterruption(lostAcknowledgement: true);
        await using var context = database.CreateContext(interruption.Interceptors);
        using var userManager = new ScriptedUserManager(context);
        var target = await SeedCallerAndTargetAsync(database, context);
        interruption.Arm();

        var result = await CreateService(userManager, context).SendPasswordResetAsync(_callerId, target.Id);

        Assert.True(result.IsSuccess);
        interruption.AssertHappened();
        await using var verify = database.CreateContext();
        Assert.Equal(target.Id, Assert.Single(await verify.EmailTokens.ToListAsync()).UserId);
        await _templatedEmailSender.Received(1).SendSafeAsync(EmailTemplateNames.AdminResetPassword,
            Arg.Any<AdminResetPasswordModel>(), "target@example.com", CancellationToken.None);
        await AssertAuditCountAsync(1, AuditActions.AdminSendPasswordReset);
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisableTwoFactor_CallerLockedOrRevokedWhileWaiting_RejectsAndKeepsSessions(bool locked)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var target = await SeedCallerAndTargetAsync(database, context);
        await SeedTwoFactorSessionAsync(context, target.Id);

        await using var writer = await HoldCallerChangeAsync(database, locked,
            AppPermissions.PlatformUsers.ManageTwoFactor);
        var disable = CreateService(userManager, context).DisableTwoFactorAsync(_callerId, target.Id, "Lost device");
        await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
        await writer.CommitAsync();
        var result = await disable;

        Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await using var verify = database.CreateContext();
        var stored = await verify.Users.SingleAsync(u => u.Id == target.Id);
        Assert.True(stored.TwoFactorEnabled);
        Assert.Equal(OriginalStamp, stored.SecurityStamp);
        Assert.False(Assert.Single(await verify.RefreshTokens.ToListAsync()).IsInvalidated);
        Assert.Null(Assert.Single(await verify.Set<UserSession>().ToListAsync()).RevokedAt);
        Assert.DoesNotContain(await verify.AuditEvents.Select(e => e.Action).ToListAsync(),
            action => action == AuditActions.AdminDisableTwoFactor);
        await _templatedEmailSender.DidNotReceiveWithAnyArgs()
            .SendSafeAsync<AdminDisableTwoFactorModel>(default!, default!, default!, default);
    }

    [PostgresFact]
    public Task DisableTwoFactor_CommitSucceedsButReportsTransientFailure_CompletesOnce() =>
        AssertTwoFactorDisableSurvivesAsync(lostAcknowledgement: true);

    [PostgresFact]
    public Task DisableTwoFactor_RequestAbortedDuringCommit_CompletesOnce() =>
        AssertTwoFactorDisableSurvivesAsync(lostAcknowledgement: false);

    private async Task AssertTwoFactorDisableSurvivesAsync(bool lostAcknowledgement)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        using var interruption = new CommitInterruption(lostAcknowledgement);
        await using var context = database.CreateContext(interruption.Interceptors);
        using var userManager = new ScriptedUserManager(context);
        var target = await SeedCallerAndTargetAsync(database, context);
        await SeedTwoFactorSessionAsync(context, target.Id);
        interruption.Arm();

        var result = await CreateService(userManager, context)
            .DisableTwoFactorAsync(_callerId, target.Id, "Lost device", interruption.RequestToken);

        Assert.True(result.IsSuccess);
        interruption.AssertHappened();
        await using var verify = database.CreateContext();
        var stored = await verify.Users.SingleAsync(u => u.Id == target.Id);
        Assert.False(stored.TwoFactorEnabled);
        Assert.NotEqual(OriginalStamp, stored.SecurityStamp);
        Assert.True(Assert.Single(await verify.RefreshTokens.ToListAsync()).IsInvalidated);
        Assert.NotNull(Assert.Single(await verify.Set<UserSession>().ToListAsync()).RevokedAt);
        Assert.True(Assert.Single(await verify.TwoFactorChallenges.ToListAsync()).IsUsed);
        var receipt = await AssertSingleAccountReceiptAsync(verify, AuditActions.AdminDisableTwoFactor, target.Id);
        Assert.Contains("Lost device", receipt.Metadata);
        await _templatedEmailSender.Received(1).SendSafeAsync(EmailTemplateNames.AdminDisableTwoFactor,
            Arg.Any<AdminDisableTwoFactorModel>(), "target@example.com", CancellationToken.None);
    }

    /// <summary>Accepts only the fixed token <see cref="ScriptedUserManager"/> generates for email confirmation.</summary>
    private sealed class ConfirmTokenProvider : IUserTwoFactorTokenProvider<ApplicationUser>
    {
        public Task<string> GenerateAsync(string purpose, UserManager<ApplicationUser> manager, ApplicationUser user) =>
            Task.FromResult("confirm-token");

        public Task<bool> ValidateAsync(string purpose, string token, UserManager<ApplicationUser> manager,
            ApplicationUser user) => Task.FromResult(token == "confirm-token");

        public Task<bool> CanGenerateTwoFactorTokenAsync(UserManager<ApplicationUser> manager, ApplicationUser user) =>
            Task.FromResult(false);
    }

    /// <summary>Enables two-factor authentication on the target and stores one live session with an open challenge.</summary>
    private async Task SeedTwoFactorSessionAsync(MyProjectDbContext context, Guid targetId)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var session = Guid.NewGuid();
        await context.Users.Where(u => u.Id == targetId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.TwoFactorEnabled, true));
        context.Add(new UserSession
        {
            Id = session,
            UserId = targetId,
            CreatedAt = now,
            ExpiresAt = now.AddDays(7),
            IsPersistent = false
        });
        context.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            Token = "hashed",
            UserId = targetId,
            SessionId = session,
            CreatedAt = now,
            ExpiredAt = now.AddDays(7)
        });
        context.TwoFactorChallenges.Add(new TwoFactorChallenge
        {
            Id = Guid.NewGuid(),
            Token = "challenge",
            UserId = targetId,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(5)
        });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
    }

    /// <summary>
    /// Asserts that the account change committed exactly one audit receipt naming the caller and the target, stored
    /// with the change rather than logged afterwards.
    /// </summary>
    private async Task<AuditEvent> AssertSingleAccountReceiptAsync(MyProjectDbContext verify, string action,
        Guid targetId)
    {
        var receipt = Assert.Single(await verify.AuditEvents.ToListAsync());
        Assert.Equal(action, receipt.Action);
        Assert.Equal(_callerId, receipt.UserId);
        Assert.Equal(AuditTargetTypes.User, receipt.TargetEntityType);
        Assert.Equal(targetId, receipt.TargetEntityId);
        await AssertAuditCountAsync(0, action);
        return receipt;
    }

    /// <summary>Stores the caller's account holding an Admin role with <c>platform.users.manage</c>.</summary>
    private async Task SeedCreatingCallerAsync(MyProjectDbContext context)
    {
        context.Users.Add(CreateStoredUser(_callerId, "caller@example.com"));
        await context.SaveChangesAsync();
        TestRoles.SeedPlatformAssigned(context, _callerId, AppRoles.Admin, AppPermissions.PlatformUsers.Manage);
        context.ChangeTracker.Clear();
    }

    /// <summary>
    /// Holds a write to the caller's account row together with either an administrative lock of the caller
    /// (whose receipt is committed first) or the removal of the <paramref name="permission"/> grant
    /// (<c>platform.users.assign_roles</c> by default).
    /// </summary>
    private async Task<UncommittedWrite> HoldCallerChangeAsync(IdentityPostgresDatabase database, bool locked,
        string permission = AppPermissions.PlatformUsers.AssignRoles)
    {
        if (!locked)
        {
            return await UncommittedWrite.HoldAsync(database, """
                WITH revoked AS (DELETE FROM auth."RoleClaims" WHERE "ClaimValue" = @permission)
                UPDATE auth."Users" SET "SecurityStamp" = 'rotated' WHERE "Id" = @caller
                """, ("permission", permission), ("caller", _callerId));
        }

        var receipt = Guid.NewGuid();
        await using (var audit = database.CreateContext())
        {
            audit.AuditEvents.Add(new AuditEvent
            {
                Id = receipt,
                Action = AuditActions.AdminLockUser,
                TargetEntityType = AuditTargetTypes.User,
                TargetEntityId = _callerId,
                CreatedAt = _clock.GetUtcNow().UtcDateTime
            });
            await audit.SaveChangesAsync();
        }

        return await UncommittedWrite.HoldAsync(database, """
            WITH incident AS (INSERT INTO auth."AdministrativeLocks" ("UserId", "LockId") VALUES (@caller, @receipt))
            UPDATE auth."Users" SET "SecurityStamp" = 'locked' WHERE "Id" = @caller
            """, ("caller", _callerId), ("receipt", receipt));
    }

    /// <summary>
    /// Stores a rank-0 custom platform role granting nothing, resolvable by id through the role manager as the
    /// instance <paramref name="context"/> tracks.
    /// </summary>
    private async Task<ApplicationRole> SeedAssignableRoleAsync(MyProjectDbContext context)
    {
        var role = TestRoles.CreatePlatform("Support");
        context.Roles.Add(role);
        await context.SaveChangesAsync();
        _roleManager.FindByIdAsync(role.Id.ToString()).Returns(role);
        return role;
    }

    private async Task AssertSingleRoleReceiptAsync(MyProjectDbContext verify, string action, Guid targetId)
    {
        var receipt = Assert.Single(await verify.AuditEvents.ToListAsync());
        Assert.Equal(action, receipt.Action);
        Assert.Equal(_callerId, receipt.UserId);
        Assert.Equal(AuditTargetTypes.User, receipt.TargetEntityType);
        Assert.Equal(targetId, receipt.TargetEntityId);
        await AssertAuditCountAsync(0, action);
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
        var audit = Assert.Single(await verify.AuditEvents.ToListAsync());
        Assert.Equal(AuditActions.AdminDeleteUser, audit.Action);
        Assert.Equal(_callerId, audit.UserId);
        Assert.Equal(target.Id, audit.TargetEntityId);
        Assert.Equal(AuditTargetTypes.User, audit.TargetEntityType);
    }

    [PostgresFact]
    public async Task DeleteUser_AnotherRequestDeletedAfterRollback_DoesNotClaimSuccess()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var setup = database.CreateContext();
        var target = await SeedCallerAndTargetAsync(database, setup);
        var interruption = new RollbackBeforeCommitInterceptor(async () =>
        {
            await using var other = database.CreateContext();
            Assert.Equal(1, await other.Users.Where(u => u.Id == target.Id).ExecuteDeleteAsync());
        });
        await using var context = database.CreateContext(interruption);
        using var userManager = new ScriptedUserManager(context);

        var result = await CreateService(userManager, context).DeleteUserAsync(_callerId, target.Id);

        Assert.Equal(ErrorMessages.Admin.UserNotFound, result.Error);
        await using var verify = database.CreateContext();
        Assert.False(await verify.Users.AnyAsync(u => u.Id == target.Id));
        Assert.Empty(await verify.AuditEvents.ToListAsync());
    }

    [PostgresFact]
    public async Task DeleteUser_AuditRejected_RollsBackAccountMembershipAndAssignment()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var target = await SeedCallerAndTargetAsync(database, context);
        await SeedWorkspaceAsync(database, Guid.NewGuid(), (target.Id, false));
        await context.Database.ExecuteSqlRawAsync("""ALTER TABLE audit."AuditEvents" ADD CHECK (false)""");

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            CreateService(userManager, context).DeleteUserAsync(_callerId, target.Id));

        Assert.False(context.ChangeTracker.HasChanges());
        await using var verify = database.CreateContext();
        Assert.True(await verify.Users.AnyAsync(u => u.Id == target.Id));
        var member = await verify.Set<WorkspaceMembership>().SingleAsync();
        Assert.Equal(target.Id, member.UserId);
        Assert.Equal(member.Id, (await verify.Set<WorkspaceRoleAssignment>().SingleAsync()).MembershipId);
        Assert.Empty(await verify.AuditEvents.ToListAsync());
    }

    [PostgresFact]
    public async Task DeleteUser_WorkspaceOwner_RejectsAndKeepsAccountAndMemberships()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var target = await SeedCallerAndTargetAsync(database, context);
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        await SeedWorkspaceAsync(database, first, (target.Id, true));
        await SeedWorkspaceAsync(database, second, (target.Id, false));
        await context.Set<Workspace>().Where(w => w.Id == first)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.Status, WorkspaceStatus.Suspended));

        var result = await CreateService(userManager, context).DeleteUserAsync(_callerId, target.Id);

        Assert.Equal(ErrorMessages.Admin.WorkspaceOwnerCannotDelete, result.Error);
        await using var verify = database.CreateContext();
        Assert.True(await verify.Users.AnyAsync(user => user.Id == target.Id));
        Assert.Equal(2, await verify.Set<WorkspaceMembership>().CountAsync(m => m.UserId == target.Id));
        Assert.Equal(2, await verify.Set<WorkspaceRoleAssignment>().CountAsync());
        Assert.Empty(await verify.AuditEvents.ToListAsync());
    }

    [PostgresFact]
    public async Task DeleteUser_Member_RemovesOnlyTheirMembershipsAndGrants()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var target = await SeedCallerAndTargetAsync(database, context);
        var (first, second, unrelated) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await SeedWorkspaceAsync(database, first, (_callerId, true), (target.Id, false));
        await SeedWorkspaceAsync(database, second, (target.Id, false));
        await SeedWorkspaceAsync(database, unrelated, (_callerId, true));

        var result = await CreateService(userManager, context).DeleteUserAsync(_callerId, target.Id);

        Assert.True(result.IsSuccess);
        await using var verify = database.CreateContext();
        Assert.False(await verify.Users.AnyAsync(user => user.Id == target.Id));
        var memberships = await verify.Set<WorkspaceMembership>().ToListAsync();
        Assert.Equal(2, memberships.Count);
        Assert.All(memberships, m => Assert.True(m.UserId == _callerId && m.IsOwner));
        var assignments = await verify.Set<WorkspaceRoleAssignment>().ToListAsync();
        Assert.Equal(memberships.Select(m => m.Id).Order(), assignments.Select(a => a.MembershipId).Order());
        Assert.Equal(3, await verify.Set<Workspace>().CountAsync());
        Assert.Equal(3, await verify.Set<WorkspaceRole>().CountAsync());
        var audit = Assert.Single(await verify.AuditEvents.ToListAsync());
        Assert.Equal(AuditActions.AdminDeleteUser, audit.Action);
        Assert.Equal(_callerId, audit.UserId);
        Assert.Equal(target.Id, audit.TargetEntityId);
        Assert.Equal(AuditTargetTypes.User, audit.TargetEntityType);
    }

    [PostgresFact]
    public async Task DeleteUser_StaleAccount_RollsBackMembershipAndRoleDeletion()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var target = await SeedCallerAndTargetAsync(database, context);
        var workspace = Guid.NewGuid();
        await SeedWorkspaceAsync(database, workspace, (target.Id, false));

        // Identity still tracks the old stamp. Its guarded delete fails after the
        // membership and cascading role assignment deletes have run in PostgreSQL.
        await using var editor = database.CreateContext();
        await editor.Users.Where(u => u.Id == target.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.ConcurrencyStamp, "changed"));

        var result = await CreateService(userManager, context).DeleteUserAsync(_callerId, target.Id);

        Assert.Equal(ErrorMessages.Admin.DeleteFailed, result.Error);
        await using var verify = database.CreateContext();
        Assert.True(await verify.Users.AnyAsync(u => u.Id == target.Id));
        var member = await verify.Set<WorkspaceMembership>().SingleAsync();
        Assert.Equal(target.Id, member.UserId);
        Assert.Equal(member.Id, (await verify.Set<WorkspaceRoleAssignment>().SingleAsync()).MembershipId);
        Assert.Empty(await verify.AuditEvents.ToListAsync());
    }

    [PostgresFact]
    public async Task DeleteUser_RepeatedMembershipConflict_StopsAfterThreeAttemptsWithCleanTracker()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var target = await SeedCallerAndTargetAsync(database, context);
        await SeedWorkspaceAsync(database, Guid.NewGuid(), (target.Id, false));
        // Sequence increments survive rollback. Fail each attempt with the same constraint
        // PostgreSQL reports for the concurrent insert exercised below.
        await context.Database.ExecuteSqlRawAsync("""
            CREATE SEQUENCE deletion_attempts;
            CREATE FUNCTION refuse_delete() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM nextval('deletion_attempts');
                RAISE EXCEPTION 'membership conflict' USING
                    ERRCODE = '23503', CONSTRAINT = 'FK_WorkspaceMemberships_Users_UserId';
            END $$;
            CREATE TRIGGER refuse_delete BEFORE DELETE ON auth."Users"
                FOR EACH ROW EXECUTE FUNCTION refuse_delete();
            """);

        var result = await CreateService(userManager, context).DeleteUserAsync(_callerId, target.Id);

        Assert.Equal(ErrorMessages.Admin.DeleteFailed, result.Error);
        Assert.False(context.ChangeTracker.HasChanges());
        await using var verify = database.CreateContext();
        Assert.Equal(3, await verify.Database.SqlQuery<long>(
            $"""SELECT last_value AS "Value" FROM deletion_attempts""").SingleAsync());
        Assert.True(await verify.Users.AnyAsync(u => u.Id == target.Id));
        Assert.True(await verify.Set<WorkspaceMembership>().AnyAsync(m => m.UserId == target.Id));
        Assert.Empty(await verify.AuditEvents.ToListAsync());
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteUser_MembershipInsertedConcurrently_DecidesFromTheCommittedMembership(bool owner)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var target = await SeedCallerAndTargetAsync(database, context);
        var workspace = Guid.NewGuid();
        await SeedWorkspaceAsync(database, workspace);

        await using var writer = await UncommittedWrite.HoldAsync(database, """
            INSERT INTO auth."WorkspaceMemberships" ("TenantId", "Id", "UserId", "Owner", "Suspended")
            VALUES (@workspace, @membership, @user, @owner, false)
            """, ("workspace", workspace), ("membership", Guid.NewGuid()), ("user", target.Id), ("owner", owner));

        var deletion = CreateService(userManager, context).DeleteUserAsync(_callerId, target.Id);
        await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
        await writer.CommitAsync();
        var result = await deletion;

        await using var verify = database.CreateContext();
        if (owner)
        {
            Assert.Equal(ErrorMessages.Admin.WorkspaceOwnerCannotDelete, result.Error);
            Assert.True(await verify.Users.AnyAsync(user => user.Id == target.Id));
            Assert.Single(await verify.Set<WorkspaceMembership>().ToListAsync());
        }
        else
        {
            Assert.True(result.IsSuccess);
            Assert.False(await verify.Users.AnyAsync(user => user.Id == target.Id));
            Assert.Empty(await verify.Set<WorkspaceMembership>().ToListAsync());
        }
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteUser_RetryAfterLossOfAuthority_PreservesAccountAndMembership(bool demoted)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var target = await SeedCallerAndTargetAsync(database, context);
        var workspace = Guid.NewGuid();
        await SeedWorkspaceAsync(database, workspace);

        // Revoke only one prerequisite while a concurrent membership forces a retry.
        await using var writer = await UncommittedWrite.HoldAsync(database, """
            INSERT INTO auth."WorkspaceMemberships" ("TenantId", "Id", "UserId", "Owner", "Suspended")
            VALUES (@workspace, @membership, @user, false, false)
            """, ("workspace", workspace), ("membership", Guid.NewGuid()), ("user", target.Id));
        var deletion = CreateService(userManager, context).DeleteUserAsync(_callerId, target.Id);
        await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
        await using var editor = database.CreateContext();
        if (demoted)
        {
            Assert.Equal(1, await editor.Roles.Where(r => r.Name == AppRoles.Admin)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Rank, 0)));
        }
        else
        {
            Assert.Equal(1, await editor.RoleClaims.Where(c => c.ClaimValue == AppPermissions.PlatformUsers.Manage)
                .ExecuteDeleteAsync());
        }
        await writer.CommitAsync();

        var result = await deletion;
        Assert.Equal(demoted ? ErrorMessages.Admin.HierarchyInsufficient : ErrorMessages.Auth.InsufficientPermissions,
            result.Error);
        if (!demoted)
        {
            Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        }
        await using var verify = database.CreateContext();
        Assert.True(await verify.Users.AnyAsync(u => u.Id == target.Id));
        Assert.True(await verify.Set<WorkspaceMembership>().AnyAsync(m => m.UserId == target.Id));
        Assert.Empty(await verify.AuditEvents.ToListAsync());
    }

    [PostgresFact]
    public async Task DeleteUser_PromotedToOwnerConcurrently_Rejects()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var target = await SeedCallerAndTargetAsync(database, context);
        var workspace = Guid.NewGuid();
        await SeedWorkspaceAsync(database, workspace, (_callerId, true), (target.Id, false));

        await using var writer = await UncommittedWrite.HoldAsync(database, """
            UPDATE auth."WorkspaceMemberships" SET "Owner" = true WHERE "UserId" = @user
            """, ("user", target.Id));

        var deletion = CreateService(userManager, context).DeleteUserAsync(_callerId, target.Id);
        await UncommittedWrite.WaitUntilAnotherSessionBlocksAsync(database);
        await writer.CommitAsync();
        var result = await deletion;

        Assert.Equal(ErrorMessages.Admin.WorkspaceOwnerCannotDelete, result.Error);
        await using var verify = database.CreateContext();
        Assert.True(await verify.Users.AnyAsync(user => user.Id == target.Id));
        Assert.Equal(2, await verify.Set<WorkspaceMembership>().CountAsync(m => m.IsOwner));
    }

    [PostgresFact]
    public async Task DeleteUser_OperatorTargetWithOnlyPendingOperatorRemaining_RejectsAndKeepsAccount()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var target = await SeedCallerAndTargetAsync(database, context);
        var operatorRole = TestRoles.AddOperatorRole(context, target.Id);
        TestUsers.AddOperator(context, operatorRole, invitedAt: _clock.GetUtcNow().UtcDateTime);
        TestUsers.AddOperator(context, operatorRole, emailConfirmed: false);
        await context.SaveChangesAsync();

        var result = await CreateService(userManager, context).DeleteUserAsync(_callerId, target.Id);

        Assert.Equal(ErrorMessages.Admin.LastPlatformOperatorCannotDelete, result.Error);
        await using var verify = database.CreateContext();
        Assert.True(await verify.Users.AnyAsync(u => u.Id == target.Id));
        Assert.True(await verify.UserRoles.AnyAsync(ur => ur.UserId == target.Id && ur.RoleId == operatorRole));
        Assert.Empty(await verify.AuditEvents.ToListAsync());
    }

    [PostgresFact]
    public async Task DeleteUser_OtherEligibleOperatorDeletedBeforeRetry_RejectsOnTheFreshCapture()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        Guid targetId;
        Guid operatorRole;
        Guid eligibleId;
        await using (var setup = database.CreateContext())
        {
            var target = await SeedCallerAndTargetAsync(database, setup);
            targetId = target.Id;
            operatorRole = TestRoles.AddOperatorRole(setup, targetId);
            eligibleId = TestUsers.AddOperator(setup, operatorRole);
            TestUsers.AddOperator(setup, operatorRole, invitedAt: _clock.GetUtcNow().UtcDateTime);
            await setup.SaveChangesAsync();
        }

        // A concurrent deletion cannot cascade into AdministrativeLocks until rollback releases the
        // table lock. Delete the other operator between attempts, before the next snapshot is taken.
        var conflict = new RollbackBeforeCommitInterceptor(async () =>
        {
            await using var writer = database.CreateContext();
            Assert.Equal(1, await writer.Users.Where(u => u.Id == eligibleId).ExecuteDeleteAsync());
        });
        await using var context = database.CreateContext(conflict);
        using var userManager = new ScriptedUserManager(context);
        var result = await CreateService(userManager, context).DeleteUserAsync(_callerId, targetId);

        Assert.True(conflict.Fired);
        Assert.Equal(ErrorMessages.Admin.LastPlatformOperatorCannotDelete, result.Error);
        await using var verify = database.CreateContext();
        Assert.True(await verify.UserRoles.AnyAsync(ur => ur.UserId == targetId && ur.RoleId == operatorRole));
        Assert.Empty(await verify.AuditEvents.ToListAsync());
    }

    /// <summary>Stores a workspace with one role, and a membership holding that role for each given account.</summary>
    private static async Task SeedWorkspaceAsync(IdentityPostgresDatabase database, Guid workspace,
        params (Guid UserId, bool Owner)[] members)
    {
        await using var context = database.CreateContext();
        var role = Guid.NewGuid();
        context.AddRange(new Workspace { Id = workspace, Name = "Workspace" },
            new WorkspaceRole { TenantId = workspace, Id = role, Name = "Support", NormalizedName = "SUPPORT", Rank = 10 });
        foreach (var (userId, owner) in members)
        {
            var membership = Guid.NewGuid();
            context.AddRange(new WorkspaceMembership { TenantId = workspace, Id = membership, UserId = userId, IsOwner = owner },
                new WorkspaceRoleAssignment { TenantId = workspace, MembershipId = membership, RoleId = role });
        }

        await context.SaveChangesAsync();
    }

    /// <summary>Stores an Admin caller and a target that holds the User role.</summary>
    private async Task<ApplicationUser> SeedCallerAndTargetAsync(IdentityPostgresDatabase database,
        MyProjectDbContext context)
    {
        var target = CreateStoredUser(Guid.NewGuid(), "target@example.com");
        context.Users.AddRange(CreateStoredUser(_callerId, "caller@example.com"), target);
        var assignedRole = await context.Roles.SingleAsync(r => r.Id == database.UserRoleId);
        assignedRole.Scope = RoleScope.Platform;
        context.UserRoles.Add(new IdentityUserRole<Guid> { UserId = target.Id, RoleId = assignedRole.Id });
        await context.SaveChangesAsync();
        TestRoles.SeedPlatformAssigned(context, _callerId, AppRoles.Admin, AppPermissions.PlatformUsers.Manage,
            AppPermissions.PlatformUsers.AssignRoles, AppPermissions.PlatformUsers.ManageTwoFactor);
        var userRole = TestRoles.CreatePlatform(AppRoles.User, database.UserRoleId);
        _roleManager.FindByNameAsync(AppRoles.User).Returns(userRole);
        _roleManager.FindByIdAsync(database.UserRoleId.ToString()).Returns(userRole);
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
            new PlatformOperatorGuard(context),
            Substitute.For<IFileStorageService>(),
            authOptions,
            Options.Create(new EmailOptions { FrontendBaseUrl = "https://test.example.com" }),
            Substitute.For<ILogger<AdminService>>());
    }

    private async Task AssertNothingCreatedAsync(IdentityPostgresDatabase database)
    {
        await using var verify = database.CreateContext();
        Assert.Empty(await verify.Users.Where(u => u.Id != _callerId).ToListAsync());
        Assert.Empty(await verify.UserRoles.Where(ur => ur.UserId != _callerId).ToListAsync());
        Assert.Empty(await verify.EmailTokens.ToListAsync());
        await _templatedEmailSender.DidNotReceive().SendSafeAsync(
            Arg.Any<string>(), Arg.Any<InvitationModel>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await AssertAuditCountAsync(0);
    }

    private async Task AssertCreatedOnceAsync(IdentityPostgresDatabase database, Guid userId)
    {
        await using var verify = database.CreateContext();
        var user = Assert.Single(await verify.Users.Where(u => u.Id != _callerId).ToListAsync());
        Assert.Equal(userId, user.Id);
        Assert.Empty(await verify.UserRoles.Where(ur => ur.UserId != _callerId).ToListAsync());
        await GlobalAuthorityAssertions.AssertNoGlobalAuthorityAsync(verify, userId);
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
