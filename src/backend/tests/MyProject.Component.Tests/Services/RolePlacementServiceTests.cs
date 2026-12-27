using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
using MyProject.Shared;
using Npgsql;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Placing a role relative to other roles (<see cref="RoleManagementService.GetRolePlacementsAsync"/>
/// and <see cref="RoleManagementService.SetRolePositionAsync"/>) over real Identity role storage on a
/// shared InMemory store, so a second context can stand in for a concurrent request.
/// <para>
/// The races covered here are the ones the concurrency stamps decide: a role assignment against a
/// move of the assigned role, or of a role the move shifts. InMemory cannot run the serializable
/// isolation that keeps two concurrent moves (or a move and a create or update that sets a rank)
/// from writing disjoint rows that together reorder the levels: PostgreSQL aborts one of them as a
/// serialization failure, which the retrying execution strategy re-runs and, once its retries run
/// out, the service maps to <c>roles_position_conflict</c> (<see cref="RoleManagementService.IsSerializationConflict"/>).
/// InMemory also applies the rows of a save before the conflicting one, so these tests conflict on
/// the first row a save writes or assert only the rows the conflict protects.
/// </para>
/// <para>
/// Every role placed here is a platform role. The built-in Admin and User and a tenant custom role
/// stay stored as legacy tenant-scope data at their own levels, and the caller also holds the legacy
/// Admin role with <c>roles.manage</c>: none of it may show up, block a place or lend authority.
/// </para>
/// </summary>
public class RolePlacementServiceTests : IDisposable
{
    private static readonly string[] CallerPermissions =
    [
        AppPermissions.PlatformRoles.View, AppPermissions.PlatformRoles.Manage, AppPermissions.PlatformUsers.View,
        AppPermissions.PlatformUsers.Manage, AppPermissions.PlatformUsers.AssignRoles
    ];

    private readonly InMemoryDatabaseRoot _databaseRoot = new();
    private readonly string _databaseName = Guid.NewGuid().ToString();
    private readonly ConcurrentRoleWriteInterceptor _concurrentRoleWrites = new();
    private readonly MyProjectDbContext _dbContext;
    private readonly IAuditService _auditService = Substitute.For<IAuditService>();
    private readonly Guid _callerId = Guid.NewGuid();
    /// <summary>The caller's own platform role at rank 200: a fixed level that anchors places.</summary>
    private readonly ApplicationRole _admin;

    /// <summary>A platform role at rank 100 granting a permission the caller lacks: a fixed level that anchors places.</summary>
    private readonly ApplicationRole _user;

    /// <summary>Legacy tenant-scope roles: never listed, anchored, moved or shifted.</summary>
    private readonly ApplicationRole _legacyAdmin;
    private readonly ApplicationRole _legacyCustom;

    public RolePlacementServiceTests()
    {
        _dbContext = TestDbContextFactory.Create(_databaseName, _databaseRoot, _concurrentRoleWrites);
        TestRoles.Seed(_dbContext, AppRoles.Superuser);
        _legacyAdmin = TestRoles.SeedAssigned(_dbContext, _callerId, AppRoles.Admin,
            AppPermissions.Roles.View, AppPermissions.Roles.Manage, AppPermissions.Users.View);
        TestRoles.Seed(_dbContext, AppRoles.User);
        _legacyCustom = TestRoles.Seed(_dbContext, "LegacyLead");
        _legacyCustom.Rank = 175;
        _dbContext.SaveChanges();
        _admin = AddRole("Operations", 200, CallerPermissions);
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _callerId, RoleId = _admin.Id });
        _user = AddRole("Staff", 100, AppPermissions.PlatformUsers.ViewPii);
        AddUser(_callerId, emailConfirmed: true);
        _dbContext.ChangeTracker.Clear();
    }

    public void Dispose()
    {
        _dbContext.Dispose();
    }

    #region Read model

    [Fact]
    public async Task GetPlacements_UnknownRole_ReturnsNotFound()
    {
        var result = await CreateService().GetRolePlacementsAsync(Guid.NewGuid(), _callerId);

        Assert.Equal(ErrorMessages.Roles.RoleNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task GetPlacements_ListsThePlacesWithTheirOutcome()
    {
        var superuser = await _dbContext.Roles.SingleAsync(r => r.Name == AppRoles.Superuser);
        var support = AddRole("Support", 150);
        var auditor = AddRole("Auditor", 0);

        var result = await CreateService().GetRolePlacementsAsync(auditor.Id, _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal((auditor.Id, 0), (result.Value.RoleId, result.Value.CurrentRank));
        Assert.Equal(
            [
                (superuser.Id, RolePlacement.Above, false, RolePlacementLockReason.AtOrAboveCallerRank, false),
                (superuser.Id, RolePlacement.SameAs, false, RolePlacementLockReason.AtOrAboveCallerRank, false),
                (superuser.Id, RolePlacement.Below, false, RolePlacementLockReason.AtOrAboveCallerRank, false),
                (_admin.Id, RolePlacement.SameAs, false, RolePlacementLockReason.AtOrAboveCallerRank, false),
                (_admin.Id, RolePlacement.Below, true, null, false),
                (support.Id, RolePlacement.SameAs, true, null, false),
                (support.Id, RolePlacement.Below, true, null, false),
                (_user.Id, RolePlacement.SameAs, true, null, false),
                (_user.Id, RolePlacement.Below, true, null, false),
                ((Guid?)null, RolePlacement.NoAuthority, false, RolePlacementLockReason.CurrentPosition, true)
            ],
            result.Value.Options.Select(o => (o.AnchorRoleId, o.Placement, o.CanPlace, o.LockReason, o.IsCurrent)));
        Assert.Equal("Support", result.Value.Options[5].AnchorRoleName);
    }

    [Fact]
    public async Task GetPlacements_ReportsHowManyRolesAMoveShifts()
    {
        var upper = AddRole("Upper", 102);
        AddRole("Lower", 101);
        AddRole("Base", 50);
        var auditor = AddRole("Auditor", 0);

        var options = (await CreateService().GetRolePlacementsAsync(auditor.Id, _callerId)).Value.Options;

        var squeezed = options.Single(o => o.AnchorRoleId == upper.Id && o.Placement == RolePlacement.Below);
        Assert.True(squeezed.CanPlace);
        Assert.Equal(1, squeezed.RespacedRoleCount);
    }

    [Fact]
    public async Task GetPlacements_UnverifiedHolder_LocksEveryRaise()
    {
        var auditor = AddRole("Auditor", 0);
        AddHolder(auditor.Id, emailConfirmed: false);

        var options = (await CreateService().GetRolePlacementsAsync(auditor.Id, _callerId)).Value.Options;

        // The places on or over the caller's own level fail on rank first; every other one is a raise
        var superuserId = (await _dbContext.Roles.SingleAsync(r => r.Name == AppRoles.Superuser)).Id;
        var overCaller = options.Where(o => o.AnchorRoleId == superuserId
                                            || (o.AnchorRoleId == _admin.Id && o.Placement != RolePlacement.Below))
            .ToList();
        Assert.Equal(4, overCaller.Count);
        Assert.All(overCaller, o => Assert.Equal(RolePlacementLockReason.AtOrAboveCallerRank, o.LockReason));
        Assert.All(options.Except(overCaller).Where(o => o.Placement != RolePlacement.NoAuthority),
            o => Assert.Equal(RolePlacementLockReason.HoldersNotVerified, o.LockReason));
    }

    [Fact]
    public async Task GetPlacements_WithoutRolesManage_LocksEveryPlaceAndSkipsTheHolders()
    {
        var viewerId = Guid.NewGuid();
        var steward = AddRole("Steward", 180, AppPermissions.PlatformRoles.View);
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = viewerId, RoleId = steward.Id });
        _dbContext.SaveChanges();
        var auditor = AddRole("Auditor", 0);
        AddHolder(auditor.Id, emailConfirmed: false);

        var options = (await CreateService().GetRolePlacementsAsync(auditor.Id, viewerId)).Value.Options;

        Assert.All(options, o =>
        {
            Assert.False(o.CanPlace);
            Assert.Equal(RolePlacementLockReason.RolesManageNotHeld, o.LockReason);
            Assert.Equal(0, o.RespacedRoleCount);
        });
        Assert.True(options[^1].IsCurrent);
    }

    [Fact]
    public async Task GetPlacements_TenantRole_ReturnsNotFound()
    {
        foreach (var legacy in new[] { _legacyAdmin, _legacyCustom })
        {
            var result = await CreateService().GetRolePlacementsAsync(legacy.Id, _callerId);

            AssertRefused(result, ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound);
        }
    }

    [Fact]
    public async Task GetPlacements_SystemRole_IsFixedEverywhere()
    {
        var superuser = await _dbContext.Roles.SingleAsync(r => r.Name == AppRoles.Superuser);

        var options = (await CreateService().GetRolePlacementsAsync(superuser.Id, _callerId)).Value.Options;

        Assert.NotEmpty(options);
        Assert.All(options, o => Assert.Equal(RolePlacementLockReason.SystemRoleFixed, o.LockReason));
        Assert.DoesNotContain(options, o => o.AnchorRoleId == _legacyAdmin.Id || o.AnchorRoleId == _legacyCustom.Id);
    }

    [Fact]
    public async Task GetPlacements_OnlyAPlatformRolesManager_CanPlace()
    {
        // The legacy Admin role grants roles.manage and outranks the platform role, yet lends nothing
        var legacyOnlyId = AddUser(Guid.NewGuid(), emailConfirmed: true);
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = legacyOnlyId, RoleId = _legacyAdmin.Id });
        var mixedId = AddUser(Guid.NewGuid(), emailConfirmed: true);
        var low = AddRole("Coordinator", 50, AppPermissions.PlatformRoles.Manage);
        _dbContext.UserRoles.AddRange(
            new IdentityUserRole<Guid> { UserId = mixedId, RoleId = _legacyAdmin.Id },
            new IdentityUserRole<Guid> { UserId = mixedId, RoleId = low.Id });
        _dbContext.SaveChanges();
        var auditor = AddRole("Auditor", 0);

        var legacyOnly = (await CreateService().GetRolePlacementsAsync(auditor.Id, legacyOnlyId)).Value.Options;
        Assert.All(legacyOnly, o => Assert.Equal(RolePlacementLockReason.RolesManageNotHeld, o.LockReason));
        AssertRefused(await CreateService().SetRolePositionAsync(auditor.Id,
                new SetRolePositionInput(null, RolePlacement.NoAuthority), legacyOnlyId),
            ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden);

        // Platform rank 50 counts, the legacy rank 200 does not: nothing at or above 50 is placeable
        var mixed = (await CreateService().GetRolePlacementsAsync(auditor.Id, mixedId)).Value.Options;
        Assert.All(mixed.Where(o => o.CanPlace), o => Assert.True(
            o.Placement == RolePlacement.Below && o.AnchorRoleId == low.Id));
        Assert.Single(mixed, o => o.CanPlace);
    }

    #endregion

    #region Move

    [Fact]
    public async Task SetPosition_MovesTheRole_WritesItsStamp_AndAudits()
    {
        var auditor = AddRole("Auditor", 0);
        var stamp = auditor.ConcurrencyStamp;

        var result = await CreateService().SetRolePositionAsync(auditor.Id,
            new SetRolePositionInput(_admin.Id, RolePlacement.Below), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal(150, result.Value.Rank);
        Assert.Empty(result.Value.RespacedRoleIds);
        var stored = await StoredRoleAsync(auditor.Id);
        Assert.Equal(150, stored.Rank);
        Assert.NotEqual(stamp, stored.ConcurrencyStamp);
        await AssertCommittedAuditAsync(auditor.Id,
            $$"""{"role":"Auditor","rank":150,"previousRank":0,"anchorRoleId":"{{_admin.Id}}","placement":"Below","respacedRoleIds":[],"authorityScope":"platform"}""");
    }

    [Fact]
    public async Task SetPosition_NoAuthority_RecordsNoAnchor()
    {
        var support = AddRole("Support", 150);

        var result = await CreateService().SetRolePositionAsync(support.Id,
            new SetRolePositionInput(null, RolePlacement.NoAuthority), _callerId);

        Assert.Equal(0, result.Value.Rank);
        await AssertCommittedAuditAsync(support.Id,
            """{"role":"Support","rank":0,"previousRank":150,"anchorRoleId":null,"placement":"NoAuthority","respacedRoleIds":[],"authorityScope":"platform"}""");
    }

    [Fact]
    public async Task SetPosition_Respacing_ShiftsTheRoles_AndAuditsEachOne()
    {
        var upper = AddRole("Upper", 152);
        var lower = AddRole("Lower", 151);
        AddRole("Base", 120);
        var auditor = AddRole("Auditor", 0);
        var lowerStamp = lower.ConcurrencyStamp;

        var result = await CreateService().SetRolePositionAsync(auditor.Id,
            new SetRolePositionInput(upper.Id, RolePlacement.Below), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal(151, result.Value.Rank);
        Assert.Equal([lower.Id], result.Value.RespacedRoleIds);
        var storedLower = await StoredRoleAsync(lower.Id);
        Assert.Equal(150, storedLower.Rank);
        Assert.NotEqual(lowerStamp, storedLower.ConcurrencyStamp);
        Assert.Equal(152, (await StoredRoleAsync(upper.Id)).Rank);
        await AssertCommittedAuditAsync(auditor.Id,
            $$"""{"role":"Auditor","rank":151,"previousRank":0,"anchorRoleId":"{{upper.Id}}","placement":"Below","respacedRoleIds":["{{lower.Id}}"],"authorityScope":"platform"}""");
        await AssertCommittedAuditAsync(lower.Id,
            $$"""{"role":"Lower","rank":150,"previousRank":151,"respacedFor":"{{auditor.Id}}","authorityScope":"platform"}""");
    }

    [Fact]
    public async Task SetPosition_SplittingATieByLoweringThePartner_KeepsTheRankAndAuditsTheShift()
    {
        AddRole("Locked", 152, AppPermissions.PlatformUsers.ViewPii);
        var support = AddRole("Support", 151);
        var helpdesk = AddRole("Helpdesk", 151);
        AddRole("Base", 120);

        var result = await CreateService().SetRolePositionAsync(support.Id,
            new SetRolePositionInput(helpdesk.Id, RolePlacement.Above), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal(151, result.Value.Rank);
        Assert.Equal([helpdesk.Id], result.Value.RespacedRoleIds);
        Assert.Equal(150, (await StoredRoleAsync(helpdesk.Id)).Rank);
        await AssertCommittedAuditAsync(support.Id,
            $$"""{"role":"Support","rank":151,"previousRank":151,"anchorRoleId":"{{helpdesk.Id}}","placement":"Above","respacedRoleIds":["{{helpdesk.Id}}"],"authorityScope":"platform"}""");
    }

    [Fact]
    public async Task SetPosition_CurrentPlace_ChangesAndAuditsNothing()
    {
        var support = AddRole("Support", 150);
        var stamp = support.ConcurrencyStamp;

        var result = await CreateService().SetRolePositionAsync(support.Id,
            new SetRolePositionInput(_user.Id, RolePlacement.Above), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal(150, result.Value.Rank);
        Assert.Empty(result.Value.RespacedRoleIds);
        Assert.Equal(stamp, (await StoredRoleAsync(support.Id)).ConcurrencyStamp);
        await AssertNothingAuditedAsync();
    }

    [Fact]
    public async Task SetPosition_UnknownRole_ReturnsNotFound()
    {
        var result = await CreateService().SetRolePositionAsync(Guid.NewGuid(),
            new SetRolePositionInput(_user.Id, RolePlacement.Above), _callerId);

        Assert.Equal(ErrorMessages.Roles.RoleNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    public static TheoryData<string> UnknownAnchors => new() { "missing", "self", "tenant", "tenantSystem" };

    [Theory]
    [MemberData(nameof(UnknownAnchors))]
    public async Task SetPosition_AnchorThatIsNotAnotherPlatformRole_ReturnsAnchorNotFound(string anchorKind)
    {
        var auditor = AddRole("Auditor", 0);
        var anchorId = anchorKind switch
        {
            "self" => auditor.Id,
            "tenant" => _legacyCustom.Id,
            "tenantSystem" => _legacyAdmin.Id,
            _ => Guid.NewGuid()
        };

        var result = await CreateService().SetRolePositionAsync(auditor.Id,
            new SetRolePositionInput(anchorId, RolePlacement.Below), _callerId);

        AssertRefused(result, ErrorMessages.Roles.PositionAnchorNotFound, ErrorType.Validation);
    }

    [Fact]
    public async Task SetPosition_SystemRole_ReturnsRankCannotBeChanged()
    {
        var superuser = await _dbContext.Roles.SingleAsync(r => r.Name == AppRoles.Superuser);
        var support = AddRole("Support", 150);

        AssertRefused(await CreateService().SetRolePositionAsync(superuser.Id,
            new SetRolePositionInput(support.Id, RolePlacement.Above), _callerId),
            ErrorMessages.Roles.SystemRoleRankCannotBeChanged, ErrorType.Validation);
    }

    [Fact]
    public async Task SetPosition_TenantRole_ReturnsNotFoundAndWritesNothing()
    {
        var support = AddRole("Support", 150);
        var stamp = _legacyCustom.ConcurrencyStamp;

        foreach (var legacy in new[] { _legacyAdmin, _legacyCustom })
        {
            AssertRefused(await CreateService().SetRolePositionAsync(legacy.Id,
                new SetRolePositionInput(support.Id, RolePlacement.Above), _callerId),
                ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound);
        }

        var stored = await StoredRoleAsync(_legacyCustom.Id);
        Assert.Equal((175, stamp), (stored.Rank, stored.ConcurrencyStamp));
        await AssertNothingAuditedAsync();
    }

    [Fact]
    public async Task SetPosition_TenantRoleInTheGap_IsNeitherALevelNorShifted()
    {
        // Upper and Lower leave no free rank; the legacy role at 151 would otherwise make it a tie
        var upper = AddRole("Upper", 152);
        var lower = AddRole("Lower", 151);
        AddRole("Base", 120);
        var legacy = TestRoles.Seed(_dbContext, "LegacyTie");
        legacy.Rank = 151;
        _dbContext.SaveChanges();
        var legacyStamp = legacy.ConcurrencyStamp;
        _dbContext.ChangeTracker.Clear();
        var auditor = AddRole("Auditor", 0);

        var result = await CreateService().SetRolePositionAsync(auditor.Id,
            new SetRolePositionInput(upper.Id, RolePlacement.Below), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal(151, result.Value.Rank);
        Assert.Equal([lower.Id], result.Value.RespacedRoleIds);
        var storedLegacy = await StoredRoleAsync(legacy.Id);
        Assert.Equal((151, legacyStamp), (storedLegacy.Rank, storedLegacy.ConcurrencyStamp));
        Assert.Equal(175, (await StoredRoleAsync(_legacyCustom.Id)).Rank);
    }

    [Fact]
    public async Task SetPosition_RoleAtOrAboveTheCaller_ReturnsRankInsufficient()
    {
        var lead = AddRole("Lead", 200);

        AssertRefused(await CreateService().SetRolePositionAsync(lead.Id,
            new SetRolePositionInput(null, RolePlacement.NoAuthority), _callerId),
            ErrorMessages.Roles.RankInsufficient, ErrorType.Validation);
    }

    [Fact]
    public async Task SetPosition_RoleGrantingAnUnheldPermission_ReturnsForbidden()
    {
        var auditor = AddRole("Auditor", 0, AppPermissions.PlatformUsers.ViewPii);

        AssertRefused(await CreateService().SetRolePositionAsync(auditor.Id,
            new SetRolePositionInput(_user.Id, RolePlacement.Above), _callerId),
            ErrorMessages.Roles.TargetPermissionsUnheld, ErrorType.Forbidden);
    }

    [Fact]
    public async Task SetPosition_PlaceAtOrAboveTheCaller_ReturnsRankInsufficient()
    {
        var auditor = AddRole("Auditor", 0);

        AssertRefused(await CreateService().SetRolePositionAsync(auditor.Id,
            new SetRolePositionInput(_admin.Id, RolePlacement.SameAs), _callerId),
            ErrorMessages.Roles.RankInsufficient, ErrorType.Validation);
    }

    [Fact]
    public async Task SetPosition_RaiseWithAnUnverifiedHolder_ReturnsRequiresVerifiedHolders()
    {
        var auditor = AddRole("Auditor", 0);
        AddHolder(auditor.Id, emailConfirmed: false);

        AssertRefused(await CreateService().SetRolePositionAsync(auditor.Id,
            new SetRolePositionInput(_user.Id, RolePlacement.Above), _callerId),
            ErrorMessages.Roles.RankRequiresVerifiedHolders, ErrorType.Validation);
    }

    [Fact]
    public async Task SetPosition_NoRoom_ReturnsNoRoom()
    {
        var locked = AddRole("Locked", 101, AppPermissions.PlatformUsers.ViewPii);
        var auditor = AddRole("Auditor", 0);

        // User (fixed) is right under the unmanageable role, which cannot be raised either
        AssertRefused(await CreateService().SetRolePositionAsync(auditor.Id,
            new SetRolePositionInput(locked.Id, RolePlacement.Below), _callerId),
            ErrorMessages.Roles.PositionNoRoom, ErrorType.Validation);
    }

    [Fact]
    public async Task SetPosition_EverySaveConflicting_ReturnsConflictAndChangesNothing()
    {
        var auditor = AddRole("Auditor", 0);
        _concurrentRoleWrites.FailEverySave();

        var result = await CreateService().SetRolePositionAsync(auditor.Id,
            new SetRolePositionInput(_user.Id, RolePlacement.Above), _callerId);

        AssertRefused(result, ErrorMessages.Roles.PositionConflict, ErrorType.Validation);
        Assert.Equal(3, _concurrentRoleWrites.Saves);
        Assert.Equal(0, (await StoredRoleAsync(auditor.Id)).Rank);
        await AssertNothingAuditedAsync();
    }

    [Fact]
    public void IsSerializationConflict_MatchesOnlyAWrappedSerializationFailureOrDeadlock()
    {
        static PostgresException Postgres(string sqlState) => new("conflict", "ERROR", "ERROR", sqlState);

        Assert.True(RoleManagementService.IsSerializationConflict(new RetryLimitExceededException("retries",
            new DbUpdateException("save", Postgres(PostgresErrorCodes.SerializationFailure)))));
        Assert.True(RoleManagementService.IsSerializationConflict(new RetryLimitExceededException("retries",
            Postgres(PostgresErrorCodes.DeadlockDetected))));
        Assert.False(RoleManagementService.IsSerializationConflict(new RetryLimitExceededException("retries",
            Postgres(PostgresErrorCodes.ConnectionFailure))));
        Assert.False(RoleManagementService.IsSerializationConflict(new RetryLimitExceededException("retries",
            new TimeoutException())));
    }

    #endregion

    #region Races

    [Fact]
    public async Task AssignmentLoadedBeforeTheMove_FailsOnTheMovedRolesStamp()
    {
        var auditor = AddRole("Auditor", 0);
        var targetId = AddUser(Guid.NewGuid(), emailConfirmed: false);
        await using var assignContext = TestDbContextFactory.Create(_databaseName, _databaseRoot);
        var assignRoles = CreateRoleManager(assignContext);
        Assert.NotNull(await assignRoles.FindByNameAsync("Auditor"));

        var moved = await CreateService().SetRolePositionAsync(auditor.Id,
            new SetRolePositionInput(_user.Id, RolePlacement.Above), _callerId);
        Assert.True(moved.IsSuccess);

        var assignResult = await CreateAdminService(assignContext, assignRoles)
            .AssignRoleAsync(_callerId, targetId, new AssignRoleInput("Auditor"));

        // InMemory keeps the user-role row it wrote before the role conflict; PostgreSQL rolls it back
        Assert.Equal(ErrorMessages.Admin.RoleAssignFailed, assignResult.Error);
    }

    [Fact]
    public async Task AssignmentLoadedBeforeTheMove_FailsOnTheStampOfARaisedRespacedRole()
    {
        var upper = AddRole("Upper", 102);
        AddRole("Lower", 101);
        var auditor = AddRole("Auditor", 0);
        var targetId = AddUser(Guid.NewGuid(), emailConfirmed: true);
        await using var assignContext = TestDbContextFactory.Create(_databaseName, _databaseRoot);
        var assignRoles = CreateRoleManager(assignContext);
        Assert.NotNull(await assignRoles.FindByNameAsync("Upper"));

        // User (fixed) sits right under Lower, so the move raises Upper to make room
        var moved = await CreateService().SetRolePositionAsync(auditor.Id,
            new SetRolePositionInput(upper.Id, RolePlacement.Below), _callerId);
        Assert.Equal([upper.Id], moved.Value.RespacedRoleIds);

        var assignResult = await CreateAdminService(assignContext, assignRoles)
            .AssignRoleAsync(_callerId, targetId, new AssignRoleInput("Upper"));

        Assert.Equal(ErrorMessages.Admin.RoleAssignFailed, assignResult.Error);
    }

    [Fact]
    public async Task AssignmentCommittedDuringTheMove_RestartsIt_AndTheFreshReadSeesTheUnverifiedHolder()
    {
        var auditor = AddRole("Auditor", 0);
        var targetId = AddUser(Guid.NewGuid(), emailConfirmed: false);
        _concurrentRoleWrites.RunBeforeFirstSave(async () =>
        {
            await using var assignContext = TestDbContextFactory.Create(_databaseName, _databaseRoot);
            var assigned = await CreateAdminService(assignContext)
                .AssignRoleAsync(_callerId, targetId, new AssignRoleInput("Auditor"));
            Assert.True(assigned.IsSuccess);
        });

        var result = await CreateService().SetRolePositionAsync(auditor.Id,
            new SetRolePositionInput(_user.Id, RolePlacement.Above), _callerId);

        AssertRefused(result, ErrorMessages.Roles.RankRequiresVerifiedHolders, ErrorType.Validation);
        Assert.Equal(0, (await StoredRoleAsync(auditor.Id)).Rank);
        Assert.True(await HoldsAsync(targetId, auditor.Id));
    }

    [Fact]
    public async Task AssignmentCommittedDuringTheMove_ToARaisedRespacedRole_RestartsItFromFreshRows()
    {
        var upper = AddRole("Upper", 102);
        AddRole("Lower", 101);
        var auditor = AddRole("Auditor", 0);
        var targetId = AddUser(Guid.NewGuid(), emailConfirmed: true);
        _concurrentRoleWrites.RunBeforeFirstSave(async () =>
        {
            await using var assignContext = TestDbContextFactory.Create(_databaseName, _databaseRoot);
            var assigned = await CreateAdminService(assignContext)
                .AssignRoleAsync(_callerId, targetId, new AssignRoleInput("Upper"));
            Assert.True(assigned.IsSuccess);
        });

        var result = await CreateService().SetRolePositionAsync(auditor.Id,
            new SetRolePositionInput(upper.Id, RolePlacement.Below), _callerId);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, _concurrentRoleWrites.Saves);
        Assert.Equal(103, (await StoredRoleAsync(upper.Id)).Rank);
        Assert.Equal(102, (await StoredRoleAsync(auditor.Id)).Rank);
        Assert.True(await HoldsAsync(targetId, upper.Id));
    }

    #endregion

    #region Fixture

    /// <summary>
    /// Asserts one <see cref="AuditActions.AdminUpdateRole"/> event committed with the move for the role, by the
    /// caller, with the exact metadata. Placement events commit with the move, never after it.
    /// </summary>
    private async Task AssertCommittedAuditAsync(Guid roleId, string expectedMetadata)
    {
        await using var verify = TestDbContextFactory.Create(_databaseName, _databaseRoot);
        var auditEvent = Assert.Single(await verify.AuditEvents.AsNoTracking()
            .Where(e => e.TargetEntityId == roleId).ToListAsync());
        Assert.Equal((AuditActions.AdminUpdateRole, _callerId, AuditTargetTypes.Role, expectedMetadata),
            (auditEvent.Action, auditEvent.UserId, auditEvent.TargetEntityType, auditEvent.Metadata));
        Assert.Empty(_auditService.ReceivedCalls());
    }

    /// <summary>Asserts that no audit event was logged or committed.</summary>
    private async Task AssertNothingAuditedAsync()
    {
        await using var verify = TestDbContextFactory.Create(_databaseName, _databaseRoot);
        Assert.Empty(await verify.AuditEvents.AsNoTracking().ToListAsync());
        Assert.Empty(_auditService.ReceivedCalls());
    }

    /// <summary>Adds a custom platform role at the given rank with the given stored permissions.</summary>
    private ApplicationRole AddRole(string name, int rank, params string[] permissions)
    {
        var role = TestRoles.Create(name);
        role.Scope = RoleScope.Platform;
        role.Rank = rank;
        _dbContext.Roles.Add(role);
        _dbContext.RoleClaims.AddRange(permissions.Select(permission => new IdentityRoleClaim<Guid>
        {
            RoleId = role.Id,
            ClaimType = AppPermissions.ClaimType,
            ClaimValue = permission
        }));
        _dbContext.SaveChanges();
        _dbContext.ChangeTracker.Clear();
        return role;
    }

    private Guid AddUser(Guid id, bool emailConfirmed)
    {
        _dbContext.Users.Add(new ApplicationUser
        {
            Id = id,
            UserName = $"{id:N}@test.com",
            NormalizedUserName = $"{id:N}@TEST.COM",
            SecurityStamp = Guid.NewGuid().ToString(),
            EmailConfirmed = emailConfirmed
        });
        _dbContext.SaveChanges();
        _dbContext.ChangeTracker.Clear();
        return id;
    }

    private void AddHolder(Guid roleId, bool emailConfirmed)
    {
        var userId = AddUser(Guid.NewGuid(), emailConfirmed);
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = userId, RoleId = roleId });
        _dbContext.SaveChanges();
        _dbContext.ChangeTracker.Clear();
    }

    private async Task<ApplicationRole> StoredRoleAsync(Guid roleId)
    {
        await using var context = TestDbContextFactory.Create(_databaseName, _databaseRoot);
        return await context.Roles.AsNoTracking().SingleAsync(r => r.Id == roleId);
    }

    private async Task<bool> HoldsAsync(Guid userId, Guid roleId)
    {
        await using var context = TestDbContextFactory.Create(_databaseName, _databaseRoot);
        return await context.UserRoles.AnyAsync(ur => ur.UserId == userId && ur.RoleId == roleId);
    }

    private static void AssertRefused<T>(Result<T> result, Error error, ErrorType errorType)
    {
        Assert.True(result.IsFailure);
        Assert.Equal(error, result.Error);
        Assert.Equal(errorType, result.ErrorType);
    }

    private RoleManagementService CreateService() =>
        new(CreateRoleManager(_dbContext), _dbContext, Substitute.For<HybridCache>(), _auditService,
            new PermissionEscalationGuard(),
            new RoleAuthorityResolver(_dbContext), TimeProvider.System, Substitute.For<ILogger<RoleManagementService>>());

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
            new RoleAuthorityResolver(context), new PlatformOperatorGuard(context),
            Substitute.For<IFileStorageService>(), authOptions,
            Options.Create(new EmailOptions { FrontendBaseUrl = "https://example.com" }),
            Substitute.For<ILogger<AdminService>>());
    }

    /// <summary>
    /// Emulates another request writing while the placement saves its modified roles: either a
    /// concurrent write committed through another context right before the first such save (which then
    /// fails on the role's concurrency stamp, as the provider checks it), or a conflict on every such
    /// save, thrown before anything is applied.
    /// </summary>
    private sealed class ConcurrentRoleWriteInterceptor : SaveChangesInterceptor
    {
        private Func<Task>? _beforeFirstSave;
        private bool _failEverySave;

        /// <summary>The number of saves carrying a modified role.</summary>
        public int Saves { get; private set; }

        public void RunBeforeFirstSave(Func<Task> concurrentWrite) => _beforeFirstSave = concurrentWrite;

        public void FailEverySave() => _failEverySave = true;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var modifiedRoles = eventData.Context?.ChangeTracker.Entries<ApplicationRole>()
                .Where(e => e.State == EntityState.Modified)
                .ToList() ?? [];
            if (modifiedRoles.Count == 0)
            {
                return result;
            }

            Saves++;
            if (_beforeFirstSave is { } concurrentWrite)
            {
                _beforeFirstSave = null;
                await concurrentWrite();
            }

            if (_failEverySave)
            {
                throw new SimulatedRoleConflictException(modifiedRoles[0]);
            }

            return result;
        }

        private sealed class SimulatedRoleConflictException(EntityEntry conflicting)
            : DbUpdateConcurrencyException("Simulated concurrent change to a role row.")
        {
            public override IReadOnlyList<EntityEntry> Entries { get; } = [conflicting];
        }
    }

    #endregion
}
