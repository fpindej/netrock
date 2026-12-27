using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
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
using MyProject.Shared;
using Npgsql;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Exercises role changes and retries through real Identity stores. Assignment checks the role
/// stamp and removal targets the original ID even when two roles exchange names.
/// </summary>
public class RoleAssignmentRacePostgresTests
{
    private const string SupportName = "Support";
    private const string HelpdeskName = "Helpdesk";
    private static readonly DateTime InvitationSentAt = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly Guid _callerId = Guid.NewGuid();
    private readonly Guid _targetId = Guid.NewGuid();

    [PostgresFact]
    public async Task LegacyRoleById_CannotBeAssignedOrRemovedThroughPlatformAdministration()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await SeedAsync(database);
        await using var request = database.CreateContext();
        var service = CreateAdminService(request);

        var assign = await service.AssignRoleByIdAsync(_callerId, _targetId, database.UserRoleId);
        Assert.Equal(ErrorMessages.Admin.RoleNotFound, assign.Error);
        Assert.Empty(await StoredRoleIdsOfTargetAsync(database));

        await using (var setup = database.CreateContext())
        {
            setup.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _targetId, RoleId = database.UserRoleId });
            await setup.SaveChangesAsync();
        }

        var remove = await service.RemoveRoleByIdAsync(_callerId, _targetId, database.UserRoleId);
        Assert.Equal(ErrorMessages.Admin.RoleNotFound, remove.Error);
        Assert.Equal([database.UserRoleId], await StoredRoleIdsOfTargetAsync(database));
    }

    [PostgresFact]
    public async Task RemoveById_CallerDemotedOnRetry_RechecksHierarchyAndKeepsAssignment()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var (supportId, _) = await SeedAsync(database, assignBoth: true);
        var demotion = new RunOnceBeforeSaveInterceptor(
            db => db.ChangeTracker.Entries<IdentityUserRole<Guid>>().Any(e => e.State == EntityState.Deleted),
            async () =>
            {
                await using var writer = database.CreateContext();
                await writer.UserRoles.Where(ur => ur.UserId == _callerId).ExecuteDeleteAsync();
                // Force the same retry path as a PostgreSQL serializable conflict.
                throw new PostgresException("Retry after demotion", "ERROR", "ERROR", PostgresErrorCodes.SerializationFailure);
            });
        await using var request = database.CreateContext(demotion);
        var result = await CreateAdminService(request).RemoveRoleByIdAsync(_callerId, _targetId, supportId);

        Assert.True(demotion.Ran);
        Assert.Equal(ErrorMessages.Admin.HierarchyInsufficient, result.Error);
        Assert.Contains(supportId, await StoredRoleIdsOfTargetAsync(database));
    }

    [PostgresFact]
    public async Task AssignById_SystemRoleGainsPermissionBeforeSave_RejectsStaleGrant()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using (var setup = database.CreateContext())
        {
            await setup.Roles.Where(r => r.Id == database.UserRoleId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(r => r.Scope, RoleScope.Platform));
        }
        await SeedAsync(database);
        var change = new RunOnceBeforeSaveInterceptor(
            db => db.ChangeTracker.Entries<IdentityUserRole<Guid>>().Any(e => e.State == EntityState.Added),
            async () =>
            {
                await using var writer = database.CreateContext();
                var role = await writer.Roles.SingleAsync(r => r.Id == database.UserRoleId);
                role.ConcurrencyStamp = Guid.NewGuid().ToString();
                writer.RoleClaims.Add(new IdentityRoleClaim<Guid>
                {
                    RoleId = role.Id,
                    ClaimType = AppPermissions.ClaimType,
                    ClaimValue = AppPermissions.PlatformUsers.Manage
                });
                await writer.SaveChangesAsync();
            });
        await using var request = database.CreateContext(change);
        var result = await CreateAdminService(request).AssignRoleByIdAsync(_callerId, _targetId, database.UserRoleId);

        Assert.True(change.Ran);
        Assert.Equal(ErrorMessages.Admin.RoleAssignFailed, result.Error);
        Assert.Empty(await StoredRoleIdsOfTargetAsync(database));
    }

    [PostgresFact]
    public async Task AssignById_NamesSwappedBeforeTheRequest_AssignsTheOriginalId()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var (supportId, helpdeskId) = await SeedAsync(database);
        await SwapNamesAsync(database, supportId, helpdeskId);

        await using var requestContext = database.CreateContext();
        var result = await CreateAdminService(requestContext).AssignRoleByIdAsync(_callerId, _targetId, supportId);

        Assert.True(result.IsSuccess);
        Assert.Equal([supportId], await StoredRoleIdsOfTargetAsync(database));
    }

    [PostgresFact]
    public async Task RemoveByName_NamesSwappedBeforeTheRequest_ResolvesTheCurrentName()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var (supportId, helpdeskId) = await SeedAsync(database, assignBoth: true);
        await SwapNamesAsync(database, supportId, helpdeskId);

        await using var requestContext = database.CreateContext();
        var result = await CreateAdminService(requestContext).RemoveRoleAsync(_callerId, _targetId, SupportName);

        Assert.True(result.IsSuccess);
        Assert.Equal([supportId], await StoredRoleIdsOfTargetAsync(database));
    }

    [PostgresFact]
    public async Task AssignById_NamesSwappedAfterTheRoleWasRead_FailsAndStoresNoAssignment()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var (supportId, helpdeskId) = await SeedAsync(database);
        await using var requestContext = database.CreateContext();
        var requestRoles = CreateRoleManager(requestContext);
        Assert.NotNull(await requestRoles.FindByIdAsync(supportId.ToString()));

        await SwapNamesAsync(database, supportId, helpdeskId);

        var result = await CreateAdminService(requestContext, requestRoles)
            .AssignRoleByIdAsync(_callerId, _targetId, supportId);

        Assert.Equal(ErrorMessages.Admin.RoleAssignFailed, result.Error);
        Assert.Empty(await StoredRoleIdsOfTargetAsync(database));
    }

    [PostgresFact]
    public async Task AssignById_UnchangedRole_StoresTheAssignmentAndRotatesTheRoleStamp()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var (supportId, _) = await SeedAsync(database);
        var originalStamp = await RoleStampAsync(database, supportId);
        await using var requestContext = database.CreateContext();

        var result = await CreateAdminService(requestContext).AssignRoleByIdAsync(_callerId, _targetId, supportId);

        Assert.True(result.IsSuccess);
        Assert.Equal([supportId], await StoredRoleIdsOfTargetAsync(database));
        Assert.NotEqual(originalStamp, await RoleStampAsync(database, supportId));
    }

    [PostgresFact]
    public async Task RemoveById_NamesSwappedAfterTheRoleWasRead_RemovesOnlyTheRoleWithThisId()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var (supportId, helpdeskId) = await SeedAsync(database, assignBoth: true);
        await using var requestContext = database.CreateContext();
        var requestRoles = CreateRoleManager(requestContext);
        Assert.NotNull(await requestRoles.FindByIdAsync(supportId.ToString()));

        await SwapNamesAsync(database, supportId, helpdeskId);

        var result = await CreateAdminService(requestContext, requestRoles)
            .RemoveRoleByIdAsync(_callerId, _targetId, supportId);

        Assert.True(result.IsSuccess);
        Assert.Equal([helpdeskId], await StoredRoleIdsOfTargetAsync(database));
    }

    [PostgresFact]
    public async Task RemoveById_RoleNotHeld_ReturnsNotAssignedAndKeepsOtherAssignments()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var (supportId, helpdeskId) = await SeedAsync(database);
        await using (var context = database.CreateContext())
        {
            context.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _targetId, RoleId = helpdeskId });
            await context.SaveChangesAsync();
        }

        await using var requestContext = database.CreateContext();
        var result = await CreateAdminService(requestContext).RemoveRoleByIdAsync(_callerId, _targetId, supportId);

        Assert.Equal(ErrorMessages.Admin.RoleNotAssigned, result.Error);
        Assert.Equal([helpdeskId], await StoredRoleIdsOfTargetAsync(database));
    }

    [PostgresFact]
    public async Task RemoveById_PlatformOperatorRoleWithOnlyIneligibleOtherHolders_ReturnsLastRoleHolder()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await SeedAsync(database);
        await using var setup = database.CreateContext();
        var operatorRole = TestRoles.AddOperatorRole(setup, _targetId);
        TestUsers.AddOperator(setup, operatorRole, invitedAt: InvitationSentAt);
        TestUsers.AddOperator(setup, operatorRole, emailConfirmed: false);
        await setup.SaveChangesAsync();

        await using var requestContext = database.CreateContext();
        var result = await CreateAdminService(requestContext).RemoveRoleByIdAsync(_callerId, _targetId, operatorRole);

        Assert.Equal(ErrorMessages.Admin.LastRoleHolder, result.Error);
        Assert.Contains(operatorRole, await StoredRoleIdsOfTargetAsync(database));
    }

    [PostgresFact]
    public async Task RemoveById_OtherEligibleOperatorDeletedBeforeRetry_ReturnsLastRoleHolder()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await SeedAsync(database);
        await using var setup = database.CreateContext();
        var operatorRole = TestRoles.AddOperatorRole(setup, _targetId);
        var eligibleId = TestUsers.AddOperator(setup, operatorRole);
        TestUsers.AddOperator(setup, operatorRole, invitedAt: InvitationSentAt);
        await setup.SaveChangesAsync();
        // A concurrent deletion cannot cascade into AdministrativeLocks until rollback releases the
        // table lock. Delete the other operator between attempts, before the next snapshot is taken.
        var conflict = new RollbackBeforeCommitInterceptor(async () =>
        {
            await using var writer = database.CreateContext();
            Assert.Equal(1, await writer.Users.Where(u => u.Id == eligibleId).ExecuteDeleteAsync());
        });

        await using var request = database.CreateContext(conflict);
        var result = await CreateAdminService(request).RemoveRoleByIdAsync(_callerId, _targetId, operatorRole);

        Assert.True(conflict.Fired);
        Assert.Equal(ErrorMessages.Admin.LastRoleHolder, result.Error);
        Assert.Contains(operatorRole, await StoredRoleIdsOfTargetAsync(database));
    }

    /// <summary>
    /// Seeds an Admin caller holding <c>platform.users.assign_roles</c>, a verified target and two
    /// rank-0 custom roles, optionally both assigned to the target.
    /// </summary>
    private async Task<(Guid SupportId, Guid HelpdeskId)> SeedAsync(IdentityPostgresDatabase database,
        bool assignBoth = false)
    {
        await using var context = database.CreateContext();
        context.Users.AddRange(CreateStoredUser(_callerId, "caller@example.com"),
            CreateStoredUser(_targetId, "target@example.com"));
        var admin = TestRoles.CreatePlatform(AppRoles.Admin);
        var support = TestRoles.CreatePlatform(SupportName);
        var helpdesk = TestRoles.CreatePlatform(HelpdeskName);
        context.Roles.AddRange(admin, support, helpdesk);
        context.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _callerId, RoleId = admin.Id });
        context.RoleClaims.Add(new IdentityRoleClaim<Guid>
        {
            RoleId = admin.Id,
            ClaimType = AppPermissions.ClaimType,
            ClaimValue = AppPermissions.PlatformUsers.AssignRoles
        });
        if (assignBoth)
        {
            context.UserRoles.AddRange(
                new IdentityUserRole<Guid> { UserId = _targetId, RoleId = support.Id },
                new IdentityUserRole<Guid> { UserId = _targetId, RoleId = helpdesk.Id });
        }

        await context.SaveChangesAsync();
        return (support.Id, helpdesk.Id);
    }

    /// <summary>
    /// Swaps the two roles' names through <c>RoleManager.UpdateAsync</c> on another context, in three
    /// steps because role names are unique.
    /// </summary>
    private static async Task SwapNamesAsync(IdentityPostgresDatabase database, Guid supportId, Guid helpdeskId)
    {
        await using var context = database.CreateContext();
        var roles = CreateRoleManager(context);
        await RenameAsync(roles, supportId, "Swapping");
        await RenameAsync(roles, helpdeskId, SupportName);
        await RenameAsync(roles, supportId, HelpdeskName);
    }

    private static async Task RenameAsync(RoleManager<ApplicationRole> roles, Guid roleId, string name)
    {
        var role = await roles.FindByIdAsync(roleId.ToString());
        Assert.NotNull(role);
        role.Name = name;
        Assert.True((await roles.UpdateAsync(role)).Succeeded);
    }

    private async Task<List<Guid>> StoredRoleIdsOfTargetAsync(IdentityPostgresDatabase database)
    {
        await using var context = database.CreateContext();
        return await context.UserRoles.Where(ur => ur.UserId == _targetId).Select(ur => ur.RoleId).ToListAsync();
    }

    private static async Task<string?> RoleStampAsync(IdentityPostgresDatabase database, Guid roleId)
    {
        await using var context = database.CreateContext();
        return await context.Roles.Where(r => r.Id == roleId).Select(r => r.ConcurrencyStamp).SingleAsync();
    }

    private static ApplicationUser CreateStoredUser(Guid id, string email) => new()
    {
        Id = id,
        UserName = email,
        NormalizedUserName = email.ToUpperInvariant(),
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        EmailConfirmed = true,
        SecurityStamp = Guid.NewGuid().ToString()
    };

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
    /// Creates the admin service over real Identity managers on <paramref name="context"/>, the role
    /// manager shared with the test when given, so a role it already tracks stays stale.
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
            new RoleAuthorityResolver(context),
            new PlatformOperatorGuard(context),
            Substitute.For<IFileStorageService>(), authOptions,
            Options.Create(new EmailOptions { FrontendBaseUrl = "https://example.com" }),
            Substitute.For<ILogger<AdminService>>());
    }
}
