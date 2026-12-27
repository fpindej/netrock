using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Identity.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;
using Npgsql;

namespace MyProject.Component.Tests.Services;

public class PlatformOperatorGuardTests : IDisposable
{
    private static readonly Error DeletionError = ErrorMessages.Admin.LastPlatformOperatorCannotDelete;
    private static readonly Error RemovalError = ErrorMessages.Admin.LastRoleHolder;
    private static readonly Error LockError = ErrorMessages.Admin.LastPlatformOperatorCannotLock;

    private readonly MyProjectDbContext _dbContext;
    private readonly PlatformOperatorGuard _sut;
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _otherUserId = Guid.NewGuid();

    public PlatformOperatorGuardTests()
    {
        _dbContext = TestDbContextFactory.Create();
        _sut = new PlatformOperatorGuard(_dbContext);
        TestUsers.Seed(_dbContext, _userId);
        TestUsers.Seed(_dbContext, _otherUserId);
    }

    private static readonly DateTime InvitationSentAt = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Seeds a user whose account cannot recover the platform.</summary>
    private Guid SeedIneligibleUser(bool emailConfirmed, bool invitationPending)
    {
        var id = Guid.NewGuid();
        TestUsers.Seed(_dbContext, id, emailConfirmed, invitationPending ? InvitationSentAt : null);
        return id;
    }

    public void Dispose() => _dbContext.Dispose();

    /// <summary>Assigns a custom platform-operator role (platform scope, grants all permissions).</summary>
    private Guid SeedOperatorRole(Guid userId, string name)
    {
        var role = TestRoles.SeedAssigned(_dbContext, userId, name);
        role.Scope = RoleScope.Platform;
        role.GrantsAllPermissions = true;
        _dbContext.SaveChanges();
        return role.Id;
    }

    /// <summary>
    /// Assigns a custom tenant-scope role flagged to grant all permissions. The flag is inert on a
    /// tenant-scope role, so the role is not an operator role.
    /// </summary>
    private Guid SeedGrantsAllTenantRole(Guid userId, string name)
    {
        var role = TestRoles.SeedAssigned(_dbContext, userId, name);
        role.GrantsAllPermissions = true;
        _dbContext.SaveChanges();
        return role.Id;
    }

    private void Unassign(Guid userId, Guid roleId)
    {
        var assignment = _dbContext.UserRoles.Single(ur => ur.UserId == userId && ur.RoleId == roleId);
        _dbContext.UserRoles.Remove(assignment);
        _dbContext.SaveChanges();
    }

    #region User deletion

    [Fact]
    public async Task CaptureForUserDeletion_LastOperator_ReturnsCallerError()
    {
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);

        var result = await _sut.CaptureForUserDeletionAsync(_userId, DeletionError);

        Assert.True(result.IsFailure);
        Assert.Equal(DeletionError, result.Error);
        Assert.Equal(ErrorType.Validation, result.ErrorType);
    }

    [Fact]
    public async Task CaptureForUserDeletion_SecondOperatorExists_Succeeds()
    {
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);
        SeedOperatorRole(_otherUserId, "Owner");

        var capture = await _sut.CaptureForUserDeletionAsync(_userId, DeletionError);

        Assert.True(capture.IsSuccess);
        Assert.True(capture.Value.AffectsOperator);
        Assert.True((await _sut.RecheckAsync(capture.Value)).IsSuccess);
    }

    [Fact]
    public async Task CaptureForUserDeletion_NonOperator_Succeeds()
    {
        // No operator exists at all: deleting a non-operator cannot change that, so it is allowed.
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Admin);

        var capture = await _sut.CaptureForUserDeletionAsync(_userId, DeletionError);

        Assert.True(capture.IsSuccess);
        Assert.False(capture.Value.AffectsOperator);
        Assert.True((await _sut.RecheckAsync(capture.Value)).IsSuccess);
    }

    [Fact]
    public async Task CaptureForUserDeletion_UserHoldsTwoOperatorRoles_StillLastOperator_ReturnsCallerError()
    {
        // Deletion drops every assignment of the user, so holding two operator roles does not help.
        SeedOperatorRole(_userId, "Owner");
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);

        var result = await _sut.CaptureForUserDeletionAsync(_userId, DeletionError);

        Assert.True(result.IsFailure);
        Assert.Equal(DeletionError, result.Error);
    }

    [Fact]
    public async Task RecheckAfterUserDeletionCapture_OtherOperatorRemovedConcurrently_ReturnsCallerError()
    {
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);
        var otherRoleId = SeedOperatorRole(_otherUserId, "Owner");

        var capture = await _sut.CaptureForUserDeletionAsync(_userId, DeletionError);
        Assert.True(capture.IsSuccess);

        // A concurrent operation removes the only other operator between capture and recheck.
        Unassign(_otherUserId, otherRoleId);

        var recheck = await _sut.RecheckAsync(capture.Value);

        Assert.True(recheck.IsFailure);
        Assert.Equal(DeletionError, recheck.Error);
    }

    [Fact]
    public async Task CaptureForUserDeletion_GrantsAllTenantRoleHolder_IsNotAnOperator()
    {
        // The only user holds a grants-all tenant-scope role, which is not an operator role, so
        // no operator exists and the deletion does not affect one
        SeedGrantsAllTenantRole(_userId, "Owner");

        var capture = await _sut.CaptureForUserDeletionAsync(_userId, DeletionError);

        Assert.True(capture.IsSuccess);
        Assert.False(capture.Value.AffectsOperator);
    }

    [Fact]
    public async Task CaptureForUserDeletion_GrantsAllTenantRoleHolder_DoesNotCountAsSecondOperator()
    {
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);
        SeedGrantsAllTenantRole(_otherUserId, "Owner");

        var result = await _sut.CaptureForUserDeletionAsync(_userId, DeletionError);

        Assert.True(result.IsFailure);
        Assert.Equal(DeletionError, result.Error);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task CaptureForUserDeletion_OnlyRemainingOperatorIneligible_ReturnsCallerError(bool emailConfirmed,
        bool invitationPending)
    {
        // An unconfirmed or still-invited operator cannot recover the platform, so it does not count
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);
        SeedOperatorRole(SeedIneligibleUser(emailConfirmed, invitationPending), "Owner");

        var result = await _sut.CaptureForUserDeletionAsync(_userId, DeletionError);

        Assert.True(result.IsFailure);
        Assert.Equal(DeletionError, result.Error);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task CaptureForUserDeletion_IneligibleOperatorTarget_StillAffectsOperator(bool emailConfirmed,
        bool invitationPending)
    {
        // The affected side counts any operator assignment: deleting the sole operator is refused
        // even when that account is itself ineligible, and a capture never skips the recheck
        var targetId = SeedIneligibleUser(emailConfirmed, invitationPending);
        SeedOperatorRole(targetId, "Owner");

        var refused = await _sut.CaptureForUserDeletionAsync(targetId, DeletionError);
        Assert.True(refused.IsFailure);

        TestRoles.SeedAssigned(_dbContext, _otherUserId, AppRoles.Superuser);
        var capture = await _sut.CaptureForUserDeletionAsync(targetId, DeletionError);

        Assert.True(capture.IsSuccess);
        Assert.True(capture.Value.AffectsOperator);
    }

    [Fact]
    public async Task CaptureForUserDeletion_EligibleOperatorAlongsideIneligibleOnes_Succeeds()
    {
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);
        var operatorRole = SeedOperatorRole(SeedIneligibleUser(emailConfirmed: false, invitationPending: false), "Owner");
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _otherUserId, RoleId = operatorRole });
        await _dbContext.SaveChangesAsync();

        var capture = await _sut.CaptureForUserDeletionAsync(_userId, DeletionError);

        Assert.True(capture.IsSuccess);
        Assert.True((await _sut.RecheckAsync(capture.Value)).IsSuccess);
    }

    [Fact]
    public async Task CaptureForUserDeletion_RemainingOperatorTemporarilyThrottled_StillCounts()
    {
        // A failed sign-in must never prevent an unrelated operator from leaving.
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);
        SeedOperatorRole(_otherUserId, "Owner");
        var other = _dbContext.Users.Single(u => u.Id == _otherUserId);
        other.LockoutEnabled = true;
        other.LockoutEnd = DateTimeOffset.MaxValue;
        await _dbContext.SaveChangesAsync();

        var capture = await _sut.CaptureForUserDeletionAsync(_userId, DeletionError);

        Assert.True(capture.IsSuccess);
    }

    [Fact]
    public async Task RecheckAfterUserDeletionCapture_OtherOperatorRowDeletedConcurrently_ReturnsCallerError()
    {
        // The account row of the only other operator disappears between capture and recheck
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);
        SeedOperatorRole(_otherUserId, "Owner");

        var capture = await _sut.CaptureForUserDeletionAsync(_userId, DeletionError);
        Assert.True(capture.IsSuccess);

        _dbContext.Users.Remove(_dbContext.Users.Single(u => u.Id == _otherUserId));
        await _dbContext.SaveChangesAsync();

        var recheck = await _sut.RecheckAsync(capture.Value);

        Assert.True(recheck.IsFailure);
        Assert.Equal(DeletionError, recheck.Error);
    }

    #endregion

    #region Role removal

    [Fact]
    public async Task CaptureForRoleRemoval_LastOperatorAssignment_ReturnsCallerError()
    {
        var roleId = SeedOperatorRole(_userId, "Owner");

        var result = await _sut.CaptureForRoleRemovalAsync(_userId, roleId, RemovalError);

        Assert.True(result.IsFailure);
        Assert.Equal(RemovalError, result.Error);
    }

    [Fact]
    public async Task CaptureForRoleRemoval_UserHoldsTwoOperatorRoles_MayDropOne()
    {
        var ownerRoleId = SeedOperatorRole(_userId, "Owner");
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);

        var capture = await _sut.CaptureForRoleRemovalAsync(_userId, ownerRoleId, RemovalError);
        Assert.True(capture.IsSuccess);

        Unassign(_userId, ownerRoleId);

        Assert.True((await _sut.RecheckAsync(capture.Value)).IsSuccess);
    }

    [Fact]
    public async Task CaptureForRoleRemoval_SecondOperatorExists_Succeeds()
    {
        var roleId = SeedOperatorRole(_userId, "Owner");
        TestRoles.SeedAssigned(_dbContext, _otherUserId, AppRoles.Superuser);

        var capture = await _sut.CaptureForRoleRemovalAsync(_userId, roleId, RemovalError);

        Assert.True(capture.IsSuccess);
        Assert.True((await _sut.RecheckAsync(capture.Value)).IsSuccess);
    }

    [Fact]
    public async Task CaptureForRoleRemoval_NonOperatorRole_Succeeds()
    {
        // The user is the last operator, but the role being removed is not an operator role.
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);
        var adminRole = TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Admin);

        var capture = await _sut.CaptureForRoleRemovalAsync(_userId, adminRole.Id, RemovalError);

        Assert.True(capture.IsSuccess);
        Assert.False(capture.Value.AffectsOperator);
        Assert.True((await _sut.RecheckAsync(capture.Value)).IsSuccess);
    }

    [Fact]
    public async Task CaptureForRoleRemoval_GrantsAllTenantRole_IsNotAnOperatorRole()
    {
        // The user is the last operator, but the role being removed is a grants-all tenant-scope
        // role, which is not an operator role
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);
        var tenantRoleId = SeedGrantsAllTenantRole(_userId, "Owner");

        var capture = await _sut.CaptureForRoleRemovalAsync(_userId, tenantRoleId, RemovalError);

        Assert.True(capture.IsSuccess);
        Assert.False(capture.Value.AffectsOperator);
    }

    [Fact]
    public async Task RecheckAfterRoleRemovalCapture_OtherOperatorRemovedConcurrently_ReturnsCallerError()
    {
        var roleId = SeedOperatorRole(_userId, "Owner");
        var otherRole = TestRoles.SeedAssigned(_dbContext, _otherUserId, AppRoles.Superuser);

        var capture = await _sut.CaptureForRoleRemovalAsync(_userId, roleId, RemovalError);
        Assert.True(capture.IsSuccess);

        // A concurrent operation removes the only other operator between capture and recheck.
        Unassign(_otherUserId, otherRole.Id);

        var recheck = await _sut.RecheckAsync(capture.Value);

        Assert.True(recheck.IsFailure);
        Assert.Equal(RemovalError, recheck.Error);
    }

    #region Administrative lock

    [Fact]
    public async Task CheckAdministrativeLock_SoleOperator_ReturnsCallerError()
    {
        SeedOperatorRole(_userId, "Owner");

        var result = await _sut.CheckAdministrativeLockAsync(_userId, LockError);

        Assert.True(result.IsFailure);
        Assert.Equal(LockError, result.Error);
    }

    [Fact]
    public async Task CheckAdministrativeLock_SecondEligibleOperatorExists_Succeeds()
    {
        SeedOperatorRole(_userId, "Owner");
        TestRoles.SeedAssigned(_dbContext, _otherUserId, AppRoles.Superuser);

        Assert.True((await _sut.CheckAdministrativeLockAsync(_userId, LockError)).IsSuccess);
    }

    [Fact]
    public async Task CheckAdministrativeLock_NonOperator_Succeeds()
    {
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Admin);

        Assert.True((await _sut.CheckAdministrativeLockAsync(_userId, LockError)).IsSuccess);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task CheckAdministrativeLock_OnlyOtherOperatorIneligible_ReturnsCallerError(bool emailConfirmed,
        bool invitationPending)
    {
        SeedOperatorRole(_userId, "Owner");
        TestRoles.SeedAssigned(_dbContext, SeedIneligibleUser(emailConfirmed, invitationPending), AppRoles.Superuser);

        var result = await _sut.CheckAdministrativeLockAsync(_userId, LockError);

        Assert.Equal(LockError, result.Error);
    }

    [Fact]
    public async Task CheckAdministrativeLock_OtherOperatorAdministrativelyLocked_Refuses()
    {
        SeedOperatorRole(_userId, "Owner");
        TestRoles.SeedAssigned(_dbContext, _otherUserId, AppRoles.Superuser);
        _dbContext.Add(new AdministrativeLock { UserId = _otherUserId, LockId = Guid.NewGuid() });
        await _dbContext.SaveChangesAsync();

        Assert.Equal(LockError, (await _sut.CheckAdministrativeLockAsync(_userId, LockError)).Error);
    }

    [Fact]
    public async Task SerializeOperatorChanges_NonRelationalProvider_DoesNothing()
    {
        await _sut.SerializeOperatorChangesAsync(CancellationToken.None);

        Assert.Null(_dbContext.Database.CurrentTransaction);
    }

    #endregion

    [Fact]
    public async Task OperatorRoles_AreMatchedByRoleId_NotByName()
    {
        // A non-operator role sharing the operator role's name must not count as an operator.
        var operatorRoleId = SeedOperatorRole(_userId, "Owner");
        var lookalike = TestRoles.Create("Owner");
        _dbContext.Roles.Add(lookalike);
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _otherUserId, RoleId = lookalike.Id });
        await _dbContext.SaveChangesAsync();

        var result = await _sut.CaptureForRoleRemovalAsync(_userId, operatorRoleId, RemovalError);

        Assert.True(result.IsFailure);
        Assert.Equal(RemovalError, result.Error);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task CaptureForRoleRemoval_OnlyRemainingOperatorIneligible_ReturnsCallerError(bool emailConfirmed,
        bool invitationPending)
    {
        var roleId = SeedOperatorRole(_userId, "Owner");
        TestRoles.SeedAssigned(_dbContext, SeedIneligibleUser(emailConfirmed, invitationPending), AppRoles.Superuser);

        var result = await _sut.CaptureForRoleRemovalAsync(_userId, roleId, RemovalError);

        Assert.True(result.IsFailure);
        Assert.Equal(RemovalError, result.Error);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task CaptureForRoleRemoval_IneligibleUserHoldsTwoOperatorRoles_MayNotDropOne(bool emailConfirmed,
        bool invitationPending)
    {
        // The user's other operator role keeps nobody able to recover the platform
        var userId = SeedIneligibleUser(emailConfirmed, invitationPending);
        var ownerRoleId = SeedOperatorRole(userId, "Owner");
        TestRoles.SeedAssigned(_dbContext, userId, AppRoles.Superuser);

        var result = await _sut.CaptureForRoleRemovalAsync(userId, ownerRoleId, RemovalError);

        Assert.True(result.IsFailure);
        Assert.Equal(RemovalError, result.Error);
    }

    #endregion

    #region IsLockTimeout

    [Fact]
    public void IsLockTimeout_LockNotAvailableFromAQuery_IsRecognized() =>
        Assert.True(PlatformOperatorGuard.IsLockTimeout(Postgres(PostgresErrorCodes.LockNotAvailable)));

    [Fact]
    public void IsLockTimeout_LockNotAvailableFromSaveChanges_IsRecognized() =>
        Assert.True(PlatformOperatorGuard.IsLockTimeout(
            new DbUpdateException("save failed", Postgres(PostgresErrorCodes.LockNotAvailable))));

    [Fact]
    public void IsLockTimeout_StatementCancelledByTheCaller_IsNotRecognized()
    {
        Assert.False(PlatformOperatorGuard.IsLockTimeout(Postgres(PostgresErrorCodes.QueryCanceled)));
        Assert.False(PlatformOperatorGuard.IsLockTimeout(
            new OperationCanceledException("cancelled", Postgres(PostgresErrorCodes.QueryCanceled))));
    }

    [Fact]
    public void IsLockTimeout_OtherTransientFailure_IsNotRecognized()
    {
        Assert.False(PlatformOperatorGuard.IsLockTimeout(Postgres(PostgresErrorCodes.SerializationFailure)));
        Assert.False(PlatformOperatorGuard.IsLockTimeout(
            new DbUpdateException("save failed", Postgres(PostgresErrorCodes.DeadlockDetected))));
    }

    private static PostgresException Postgres(string sqlState) => new("simulated", "ERROR", "ERROR", sqlState);

    #endregion
}
