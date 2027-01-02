using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using MyProject.Application.Caching.Constants;
using MyProject.Infrastructure.Caching.Services;
using MyProject.Application.Cookies;
using MyProject.Application.Cookies.Constants;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Avatar;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Application.Features.Avatar.Dtos;
using MyProject.Application.Features.FileStorage;
using MyProject.Application.Features.FileStorage.Dtos;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Identity.Dtos;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Component.Tests.Services;

public class UserServiceTests : IDisposable
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IUserContext _userContext;
    private readonly HybridCache _hybridCache;
    private readonly ICookieService _cookieService;
    private readonly IAuditService _auditService;
    private readonly IFileStorageService _fileStorageService;
    private readonly IImageProcessingService _imageProcessingService;
    private readonly MyProjectDbContext _dbContext;
    private readonly UserService _sut;

    private readonly Guid _userId = Guid.NewGuid();

    public UserServiceTests()
    {
        _userManager = IdentityMockHelpers.CreateMockUserManager();
        _userContext = Substitute.For<IUserContext>();
        _hybridCache = Substitute.ForPartsOf<NoOpHybridCache>();
        _cookieService = Substitute.For<ICookieService>();
        _auditService = Substitute.For<IAuditService>();
        _fileStorageService = Substitute.For<IFileStorageService>();
        _imageProcessingService = Substitute.For<IImageProcessingService>();
        _dbContext = TestDbContextFactory.Create();

        _sut = new UserService(
            _userManager, _userContext, _hybridCache, _dbContext, _cookieService,
            _auditService, _fileStorageService, _imageProcessingService,
            new RoleAuthorityResolver(_dbContext), new PlatformOperatorGuard(_dbContext),
            TimeProvider.System, Substitute.For<ILogger<UserService>>());
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _userManager.Dispose();
    }

    #region Audit after a saved change

    [Theory]
    [InlineData(AuditActions.ProfileUpdate)]
    [InlineData(AuditActions.AvatarUpload)]
    [InlineData(AuditActions.AvatarRemove)]
    public async Task ProfileChange_CacheEvictionThrows_StillAudits(string action)
    {
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com", HasAvatar = true };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.UpdateAsync(user).Returns(IdentityResult.Success);
        _imageProcessingService.ProcessAvatar(Arg.Any<byte[]>(), Arg.Any<string>(), Arg.Any<int>())
            .Returns(Result<ProcessedImageOutput>.Success(new ProcessedImageOutput([1], "image/webp", 1)));
        _fileStorageService.UploadAsync(Arg.Any<string>(), Arg.Any<byte[]>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>()).Returns(Result.Success());
        _fileStorageService.DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        _hybridCache.RemoveAsync(CacheKeys.User(_userId), Arg.Any<CancellationToken>())
            .Returns(_ => throw new InvalidOperationException("simulated cache failure"));
        using var request = new CancellationTokenSource();

        await Assert.ThrowsAsync<InvalidOperationException>(() => action switch
        {
            AuditActions.ProfileUpdate =>
                _sut.UpdateProfileAsync(new UpdateProfileInput("Jane", "Doe", null, null), request.Token),
            AuditActions.AvatarUpload => _sut.UploadAvatarAsync([0xFF], "photo.jpg", request.Token),
            _ => _sut.RemoveAvatarAsync(request.Token)
        });

        await AssertAuditedWithoutTheRequestToken(action);
    }

    [Fact]
    public async Task DeleteAccount_Committed_AuditsAndCleansUpWithoutTheRequestToken()
    {
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com", HasAvatar = true };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.CheckPasswordAsync(user, "correct").Returns(true);
        _userManager.DeleteAsync(user).Returns(IdentityResult.Success);
        _fileStorageService.DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        using var request = new CancellationTokenSource();

        var result = await _sut.DeleteAccountAsync(new DeleteAccountInput("correct"), request.Token);

        Assert.True(result.IsSuccess);
        Assert.Equal(AuditActions.AccountDeletion, Assert.Single(await _dbContext.AuditEvents.ToListAsync()).Action);
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.SecurityStamp(_userId), CancellationToken.None);
        await _fileStorageService.Received(1).DeleteAsync($"avatars/{_userId}.webp", CancellationToken.None);
    }

    [Fact]
    public async Task DeleteAccount_AvatarCleanupThrows_StillEndsTheSession()
    {
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com", HasAvatar = true };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.CheckPasswordAsync(user, "correct").Returns(true);
        _userManager.DeleteAsync(user).Returns(IdentityResult.Success);
        _fileStorageService.DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Result>(_ => throw new InvalidOperationException("simulated storage failure"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _sut.DeleteAccountAsync(new DeleteAccountInput("correct")));

        await _hybridCache.Received(1).RemoveAsync(CacheKeys.SecurityStamp(_userId), CancellationToken.None);
        _cookieService.Received(1).DeleteCookie(CookieNames.AccessToken);
        _cookieService.Received(1).DeleteCookie(CookieNames.RefreshToken);
    }

    private Task AssertAuditedWithoutTheRequestToken(string action) =>
        _auditService.Received(1).LogAsync(action, _userId, Arg.Any<string?>(), Arg.Any<Guid?>(),
            Arg.Any<string?>(), CancellationToken.None);

    #endregion

    #region GetCurrentUser

    [Fact]
    public async Task GetCurrentUser_Authenticated_ReturnsUserData()
    {
        var user = new ApplicationUser
        {
            Id = _userId,
            UserName = "test@example.com",
            FirstName = "John",
            LastName = "Doe"
        };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);

        var result = await _sut.GetCurrentUserAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal("test@example.com", result.Value.UserName);
        Assert.Equal("John", result.Value.FirstName);
    }

    [Fact]
    public async Task GetCurrentUser_NotAuthenticated_ReturnsUnauthorized()
    {
        _userContext.UserId.Returns((Guid?)null);

        var result = await _sut.GetCurrentUserAsync();

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.User.NotAuthenticated, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task GetCurrentUser_UserNotFound_ReturnsFailure()
    {
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns((ApplicationUser?)null);

        var result = await _sut.GetCurrentUserAsync();

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.User.NotFound, result.Error);
    }

    #endregion

    #region UpdateProfile

    [Fact]
    public async Task UpdateProfile_Valid_ReturnsUpdatedUser()
    {
        var user = new ApplicationUser
        {
            Id = _userId,
            UserName = "test@example.com"
        };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.UpdateAsync(user).Returns(IdentityResult.Success);

        var result = await _sut.UpdateProfileAsync(
            new UpdateProfileInput("Jane", "Doe", null, "Bio text"));

        Assert.True(result.IsSuccess);
        Assert.Equal("Jane", result.Value.FirstName);
        Assert.Equal("Doe", result.Value.LastName);
        await _auditService.Received(1).LogAsync(
            AuditActions.ProfileUpdate,
            userId: _userId,
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateProfile_PlatformAndTenantRoles_ReturnsOnlyPlatformAuthority()
    {
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com" };
        var superuser = TestRoles.Create(AppRoles.Superuser);
        var admin = TestRoles.Create(AppRoles.Admin);
        _dbContext.Roles.AddRange(superuser, admin);
        _dbContext.UserRoles.AddRange(
            new IdentityUserRole<Guid> { UserId = _userId, RoleId = superuser.Id },
            new IdentityUserRole<Guid> { UserId = _userId, RoleId = admin.Id });
        await _dbContext.SaveChangesAsync();
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.UpdateAsync(user).Returns(IdentityResult.Success);

        var result = await _sut.UpdateProfileAsync(new UpdateProfileInput("Jane", "Doe", null, null));

        Assert.True(result.IsSuccess);
        Assert.Equal([AppRoles.Superuser], result.Value.Roles);
        Assert.Equal(AppPermissions.Platform.Order(StringComparer.Ordinal),
            result.Value.Permissions.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(AppPermissions.Wildcard, result.Value.Permissions);
    }

    [Fact]
    public async Task UpdateProfile_PhoneUsedByAnotherAccount_SavesItLikeAnyOther()
    {
        _dbContext.Users.Add(new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = "other@example.com",
            PhoneNumber = "+420123456789"
        });
        await _dbContext.SaveChangesAsync();
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com" };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.Users.Returns(_dbContext.Users);
        _userManager.UpdateAsync(user).Returns(IdentityResult.Success);

        var result = await _sut.UpdateProfileAsync(
            new UpdateProfileInput(null, null, "+420 123 456 789", null));

        // Refusing the number would tell the caller that somebody else uses it
        Assert.True(result.IsSuccess);
        Assert.Equal("+420123456789", result.Value.PhoneNumber);
    }

    [Fact]
    public async Task UpdateProfile_NotAuthenticated_ReturnsUnauthorized()
    {
        _userContext.UserId.Returns((Guid?)null);

        var result = await _sut.UpdateProfileAsync(
            new UpdateProfileInput("Jane", null, null, null));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.User.NotAuthenticated, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task UpdateProfile_UserNotFound_ReturnsFailure()
    {
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns((ApplicationUser?)null);

        var result = await _sut.UpdateProfileAsync(
            new UpdateProfileInput("Jane", null, null, null));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.User.NotFound, result.Error);
    }

    #endregion

    #region DeleteAccount

    [Fact]
    public async Task DeleteAccount_Valid_ReturnsSuccess()
    {
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com" };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.CheckPasswordAsync(user, "correct").Returns(true);
        _userManager.DeleteAsync(user).Returns(IdentityResult.Success);

        var result = await _sut.DeleteAccountAsync(new DeleteAccountInput("correct"));

        Assert.True(result.IsSuccess);
        var audit = Assert.Single(await _dbContext.AuditEvents.ToListAsync());
        Assert.Equal(AuditActions.AccountDeletion, audit.Action);
        Assert.Equal(_userId, audit.UserId);
        Assert.Null(audit.TargetEntityId);
        Assert.Null(audit.TargetEntityType);
    }

    [Fact]
    public async Task DeleteAccount_CallerLockedAfterAuthentication_ReturnsUnauthorizedWithoutDeleting()
    {
        _userContext.UserId.Returns(_userId);
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com" };
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _dbContext.Add(new AdministrativeLock { UserId = _userId, LockId = Guid.NewGuid() });
        await _dbContext.SaveChangesAsync();

        var result = await _sut.DeleteAccountAsync(new DeleteAccountInput("correct"));

        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
        Assert.Equal(ErrorMessages.Auth.NotAuthenticated, result.Error);
        await _userManager.DidNotReceive().DeleteAsync(Arg.Any<ApplicationUser>());
        Assert.Empty(await _dbContext.AuditEvents.ToListAsync());
    }

    [Fact]
    public async Task DeleteAccount_WrongPassword_ReturnsFailure()
    {
        _userContext.UserId.Returns(_userId);
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com" };
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.CheckPasswordAsync(user, "wrong").Returns(false);

        var result = await _sut.DeleteAccountAsync(new DeleteAccountInput("wrong"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.User.DeleteInvalidPassword, result.Error);
    }

    [Fact]
    public async Task DeleteAccount_NotAuthenticated_ReturnsUnauthorized()
    {
        _userContext.UserId.Returns((Guid?)null);

        var result = await _sut.DeleteAccountAsync(new DeleteAccountInput("password"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.User.NotAuthenticated, result.Error);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task DeleteAccount_LastSuperuser_ReturnsFailure()
    {
        var user = new ApplicationUser { Id = _userId, UserName = "superuser@example.com" };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.CheckPasswordAsync(user, "correct").Returns(true);

        // Set up a single platform-operator role holder in the database
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);

        var result = await _sut.DeleteAccountAsync(new DeleteAccountInput("correct"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.User.LastPlatformOperatorCannotDelete, result.Error);
    }

    [Fact]
    public async Task DeleteAccount_WorkspaceOwner_ReturnsFailureWithoutDeleting()
    {
        var user = ArrangeDeletableUser();
        var tenant = Guid.NewGuid();
        SeedMembership(tenant, _userId, owner: true);
        SeedMembership(tenant, Guid.NewGuid(), owner: true);

        var result = await _sut.DeleteAccountAsync(new DeleteAccountInput("correct"));

        Assert.Equal(ErrorMessages.User.WorkspaceOwnerCannotDelete, result.Error);
        await _userManager.DidNotReceive().DeleteAsync(user);
        Assert.Equal(2, await _dbContext.Set<WorkspaceMembership>().CountAsync());
    }

    [Fact]
    public async Task DeleteAccount_LastSuperuserWhoOwnsWorkspace_ReportsOperatorGuardFirst()
    {
        ArrangeDeletableUser();
        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);
        SeedMembership(Guid.NewGuid(), _userId, owner: true);

        var result = await _sut.DeleteAccountAsync(new DeleteAccountInput("correct"));

        Assert.Equal(ErrorMessages.User.LastPlatformOperatorCannotDelete, result.Error);
    }

    [Fact]
    public async Task DeleteAccount_WorkspaceMember_RemovesOnlyOwnMembershipsBeforeDeleting()
    {
        var user = ArrangeDeletableUser();
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        var other = Guid.NewGuid();
        SeedMembership(first, _userId, owner: false);
        SeedMembership(second, _userId, owner: false);
        SeedMembership(first, other, owner: true);
        var remainingWhenDeleted = -1;
        _userManager.DeleteAsync(user).Returns(_ =>
        {
            remainingWhenDeleted = _dbContext.Set<WorkspaceMembership>().Count(m => m.UserId == _userId);
            return Task.FromResult(IdentityResult.Success);
        });

        var result = await _sut.DeleteAccountAsync(new DeleteAccountInput("correct"));

        Assert.True(result.IsSuccess);
        Assert.Equal(0, remainingWhenDeleted);
        var remaining = Assert.Single(await _dbContext.Set<WorkspaceMembership>().ToListAsync());
        Assert.Equal(other, remaining.UserId);
        Assert.True(remaining.IsOwner);
    }

    private ApplicationUser ArrangeDeletableUser()
    {
        var user = new ApplicationUser { Id = _userId, UserName = "member@example.com" };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.CheckPasswordAsync(user, "correct").Returns(true);
        _userManager.DeleteAsync(user).Returns(IdentityResult.Success);
        return user;
    }

    private void SeedMembership(Guid tenantId, Guid userId, bool owner)
    {
        _dbContext.Add(new WorkspaceMembership { TenantId = tenantId, Id = Guid.NewGuid(), UserId = userId, IsOwner = owner });
        _dbContext.SaveChanges();
    }

    [Fact]
    public async Task DeleteAccount_OtherOperatorRemovedDuringDelete_RecheckFailsWithoutSideEffects()
    {
        // Proves the in-transaction recheck is wired: the pre-check passes with two operators,
        // then the other operator disappears while the delete runs.
        var user = new ApplicationUser { Id = _userId, UserName = "superuser@example.com" };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.CheckPasswordAsync(user, "correct").Returns(true);

        TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);
        var otherOperatorId = Guid.NewGuid();
        TestUsers.Seed(_dbContext, otherOperatorId);
        TestRoles.SeedAssigned(_dbContext, otherOperatorId, AppRoles.Superuser);

        _userManager.DeleteAsync(user).Returns(_ =>
        {
            _dbContext.UserRoles.RemoveRange(_dbContext.UserRoles.Where(ur => ur.UserId == otherOperatorId));
            _dbContext.SaveChanges();
            return Task.FromResult(IdentityResult.Success);
        });

        var result = await _sut.DeleteAccountAsync(new DeleteAccountInput("correct"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.User.LastPlatformOperatorCannotDelete, result.Error);
        // The capture passed and the delete ran, so the failure came from the recheck
        await _userManager.Received(1).DeleteAsync(user);
        await _auditService.DidNotReceive().LogAsync(
            Arg.Any<string>(),
            userId: Arg.Any<Guid?>(),
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteAccount_DeleteFails_WritesNoAuditAndKeepsAvatarAndCookies()
    {
        // Side effects must only run after a committed delete: a failed delete must not
        // produce an AccountDeletion audit record, remove the avatar, or clear cookies.
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com", HasAvatar = true };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.CheckPasswordAsync(user, "correct").Returns(true);
        _userManager.DeleteAsync(user).Returns(IdentityResult.Failed());

        var result = await _sut.DeleteAccountAsync(new DeleteAccountInput("correct"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.User.DeleteFailed, result.Error);

        Assert.Empty(await _dbContext.AuditEvents.ToListAsync());
        await _fileStorageService.DidNotReceive()
            .DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        _cookieService.DidNotReceive().DeleteCookie(Arg.Any<string>());
    }

    [Fact]
    public async Task DeleteAccount_SuperuserWithSecondPlatformOperator_Succeeds()
    {
        var user = new ApplicationUser { Id = _userId, UserName = "superuser@example.com" };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.CheckPasswordAsync(user, "correct").Returns(true);
        _userManager.DeleteAsync(user).Returns(IdentityResult.Success);

        // A second user holding a platform-operator role satisfies the lockout invariant.
        var superuserRole = TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);
        var secondOperatorId = Guid.NewGuid();
        TestUsers.Seed(_dbContext, secondOperatorId);
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { RoleId = superuserRole.Id, UserId = secondOperatorId });
        await _dbContext.SaveChangesAsync();

        var result = await _sut.DeleteAccountAsync(new DeleteAccountInput("correct"));

        Assert.True(result.IsSuccess);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task DeleteAccount_SuperuserWithOnlyIneligibleSecondOperator_ReturnsLastPlatformOperatorCannotDelete(
        bool emailConfirmed, bool invitationPending)
    {
        // An unconfirmed or still-invited operator cannot recover the platform, so it does not count
        var user = new ApplicationUser { Id = _userId, UserName = "superuser@example.com" };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.CheckPasswordAsync(user, "correct").Returns(true);

        var superuserRole = TestRoles.SeedAssigned(_dbContext, _userId, AppRoles.Superuser);
        var secondOperatorId = Guid.NewGuid();
        TestUsers.Seed(_dbContext, secondOperatorId, emailConfirmed,
            invitationPending ? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) : null);
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { RoleId = superuserRole.Id, UserId = secondOperatorId });
        await _dbContext.SaveChangesAsync();

        var result = await _sut.DeleteAccountAsync(new DeleteAccountInput("correct"));

        Assert.Equal(ErrorMessages.User.LastPlatformOperatorCannotDelete, result.Error);
        await _userManager.DidNotReceive().DeleteAsync(Arg.Any<ApplicationUser>());
    }

    [Fact]
    public async Task DeleteAccount_Valid_ClearsSessionState()
    {
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com" };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.CheckPasswordAsync(user, "correct").Returns(true);
        _userManager.DeleteAsync(user).Returns(IdentityResult.Success);

        var result = await _sut.DeleteAccountAsync(new DeleteAccountInput("correct"));

        Assert.True(result.IsSuccess);

        // Refresh tokens cascade-delete with the user row; the service's contract is to
        // delete the user and evict the cached security stamp so in-flight access tokens
        // fail validation immediately.
        await _userManager.Received(1).DeleteAsync(user);
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.SecurityStamp(_userId));

        // Verify cookies were cleared
        _cookieService.Received(1).DeleteCookie(CookieNames.AccessToken);
        _cookieService.Received(1).DeleteCookie(CookieNames.RefreshToken);

        // Verify cache was invalidated
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.User(_userId));
    }

    #endregion

    #region UploadAvatar

    [Fact]
    public async Task UploadAvatar_Valid_UploadsAndSetsFlag()
    {
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com" };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.UpdateAsync(user).Returns(IdentityResult.Success);

        var processed = new ProcessedImageOutput([1, 2, 3], "image/webp", 3);
        _imageProcessingService.ProcessAvatar(Arg.Any<byte[]>(), Arg.Any<string>(), Arg.Any<int>())
            .Returns(Result<ProcessedImageOutput>.Success(processed));
        _fileStorageService.UploadAsync(Arg.Any<string>(), Arg.Any<byte[]>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var result = await _sut.UploadAvatarAsync([0xFF, 0xD8], "photo.jpg", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.True(user.HasAvatar);
        await _fileStorageService.Received(1).UploadAsync(
            $"avatars/{_userId}.webp", Arg.Any<byte[]>(), "image/webp", Arg.Any<CancellationToken>());
        await _hybridCache.Received().RemoveAsync(CacheKeys.User(_userId));
        await _auditService.Received(1).LogAsync(
            AuditActions.AvatarUpload, userId: _userId,
            targetEntityType: Arg.Any<string?>(), targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(), ct: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UploadAvatar_NotAuthenticated_ReturnsUnauthorized()
    {
        _userContext.UserId.Returns((Guid?)null);

        var result = await _sut.UploadAvatarAsync([0xFF], "photo.jpg", CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task UploadAvatar_ProcessingFails_ReturnsFailure()
    {
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com" };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _imageProcessingService.ProcessAvatar(Arg.Any<byte[]>(), Arg.Any<string>(), Arg.Any<int>())
            .Returns(Result<ProcessedImageOutput>.Failure(ErrorMessages.Avatar.UnsupportedFormat));

        var result = await _sut.UploadAvatarAsync([0xFF], "photo.exe", CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Avatar.UnsupportedFormat, result.Error);
        await _fileStorageService.DidNotReceive()
            .UploadAsync(Arg.Any<string>(), Arg.Any<byte[]>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UploadAvatar_StorageFails_ReturnsFailure()
    {
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com" };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);

        var processed = new ProcessedImageOutput([1, 2, 3], "image/webp", 3);
        _imageProcessingService.ProcessAvatar(Arg.Any<byte[]>(), Arg.Any<string>(), Arg.Any<int>())
            .Returns(Result<ProcessedImageOutput>.Success(processed));
        _fileStorageService.UploadAsync(Arg.Any<string>(), Arg.Any<byte[]>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.FileStorage.UploadFailed));

        var result = await _sut.UploadAvatarAsync([0xFF], "photo.jpg", CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.False(user.HasAvatar);
    }

    [Fact]
    public async Task UploadAvatar_DbUpdateFails_ReturnsFailure()
    {
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com" };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.UpdateAsync(user).Returns(IdentityResult.Failed(new IdentityError { Description = "DB error" }));

        var processed = new ProcessedImageOutput([1, 2, 3], "image/webp", 3);
        _imageProcessingService.ProcessAvatar(Arg.Any<byte[]>(), Arg.Any<string>(), Arg.Any<int>())
            .Returns(Result<ProcessedImageOutput>.Success(processed));
        _fileStorageService.UploadAsync(Arg.Any<string>(), Arg.Any<byte[]>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var result = await _sut.UploadAvatarAsync([0xFF, 0xD8], "photo.jpg", CancellationToken.None);

        Assert.True(result.IsFailure);
        await _auditService.DidNotReceive().LogAsync(
            AuditActions.AvatarUpload, userId: Arg.Any<Guid>(),
            targetEntityType: Arg.Any<string?>(), targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(), ct: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RemoveAvatar_DbUpdateFails_ReturnsFailure()
    {
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com", HasAvatar = true };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.UpdateAsync(user).Returns(IdentityResult.Failed(new IdentityError { Description = "DB error" }));
        _fileStorageService.DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var result = await _sut.RemoveAvatarAsync(CancellationToken.None);

        Assert.True(result.IsFailure);
        await _auditService.DidNotReceive().LogAsync(
            AuditActions.AvatarRemove, userId: Arg.Any<Guid>(),
            targetEntityType: Arg.Any<string?>(), targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(), ct: Arg.Any<CancellationToken>());
    }

    #endregion

    #region RemoveAvatar

    [Fact]
    public async Task RemoveAvatar_Valid_DeletesAndClearsFlag()
    {
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com", HasAvatar = true };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.UpdateAsync(user).Returns(IdentityResult.Success);
        _fileStorageService.DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var result = await _sut.RemoveAvatarAsync(CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.False(user.HasAvatar);
        await _fileStorageService.Received(1).DeleteAsync(
            $"avatars/{_userId}.webp", Arg.Any<CancellationToken>());
        await _userManager.Received(1).UpdateAsync(user);
        await _hybridCache.Received().RemoveAsync(CacheKeys.User(_userId));
        await _auditService.Received(1).LogAsync(
            AuditActions.AvatarRemove, userId: _userId,
            targetEntityType: Arg.Any<string?>(), targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(), ct: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RemoveAvatar_NotAuthenticated_ReturnsUnauthorized()
    {
        _userContext.UserId.Returns((Guid?)null);

        var result = await _sut.RemoveAvatarAsync(CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task RemoveAvatar_StorageDeleteFails_StillClearsFlag()
    {
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com", HasAvatar = true };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.UpdateAsync(user).Returns(IdentityResult.Success);
        _fileStorageService.DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.FileStorage.DeleteFailed));

        var result = await _sut.RemoveAvatarAsync(CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.False(user.HasAvatar);
        await _userManager.Received(1).UpdateAsync(user);
    }

    [Fact]
    public async Task RemoveAvatar_UserNotFound_ReturnsFailure()
    {
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns((ApplicationUser?)null);

        var result = await _sut.RemoveAvatarAsync(CancellationToken.None);

        Assert.True(result.IsFailure);
        await _fileStorageService.DidNotReceive()
            .DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    #endregion

    #region GetAvatar

    [Fact]
    public async Task GetAvatar_UserHasAvatar_ReturnsFileData()
    {
        _userContext.UserId.Returns(_userId);
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com", HasAvatar = true };
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);

        var fileData = new FileDownloadOutput([1, 2, 3], "image/webp");
        _fileStorageService.DownloadAsync($"avatars/{_userId}.webp", Arg.Any<CancellationToken>())
            .Returns(Result<FileDownloadOutput>.Success(fileData));

        var result = await _sut.GetAvatarAsync(_userId, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("image/webp", result.Value.ContentType);
    }

    [Fact]
    public async Task GetAvatar_UserNotFound_ReturnsNotFound()
    {
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(Arg.Any<string>()).Returns((ApplicationUser?)null);

        var result = await _sut.GetAvatarAsync(_userId, CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task GetAvatar_UserHasNoAvatar_ReturnsNotFound()
    {
        _userContext.UserId.Returns(_userId);
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com", HasAvatar = false };
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);

        var result = await _sut.GetAvatarAsync(_userId, CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task GetAvatar_StorageFailure_ReturnsFailure()
    {
        _userContext.UserId.Returns(_userId);
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com", HasAvatar = true };
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _fileStorageService.DownloadAsync($"avatars/{_userId}.webp", Arg.Any<CancellationToken>())
            .Returns(Result<FileDownloadOutput>.Failure(ErrorMessages.FileStorage.DownloadFailed));

        var result = await _sut.GetAvatarAsync(_userId, CancellationToken.None);

        Assert.True(result.IsFailure);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetAvatar_OtherOrMissingCaller_DoesNotReadIdentityOrStorage(bool signedIn)
    {
        _userContext.UserId.Returns(signedIn ? Guid.NewGuid() : (Guid?)null);

        var result = await _sut.GetAvatarAsync(_userId, CancellationToken.None);

        Assert.Equal(ErrorType.NotFound, result.ErrorType);
        Assert.Equal(ErrorMessages.Avatar.NotFound, result.Error);
        await _userManager.DidNotReceive().FindByIdAsync(Arg.Any<string>());
        await _fileStorageService.DidNotReceive().DownloadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    #endregion

    #region DeleteAccount Avatar Cleanup

    [Fact]
    public async Task DeleteAccount_WithAvatar_CleansUpStorage()
    {
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com", HasAvatar = true };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.CheckPasswordAsync(user, "correct").Returns(true);
        _userManager.DeleteAsync(user).Returns(IdentityResult.Success);
        _fileStorageService.DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var result = await _sut.DeleteAccountAsync(new DeleteAccountInput("correct"));

        Assert.True(result.IsSuccess);
        await _fileStorageService.Received(1).DeleteAsync(
            $"avatars/{_userId}.webp", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteAccount_AvatarCleanupFails_StillDeletesAccount()
    {
        var user = new ApplicationUser { Id = _userId, UserName = "test@example.com", HasAvatar = true };
        _userContext.UserId.Returns(_userId);
        _userManager.FindByIdAsync(_userId.ToString()).Returns(user);
        _userManager.CheckPasswordAsync(user, "correct").Returns(true);
        _userManager.DeleteAsync(user).Returns(IdentityResult.Success);
        _fileStorageService.DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.FileStorage.DeleteFailed));

        var result = await _sut.DeleteAccountAsync(new DeleteAccountInput("correct"));

        Assert.True(result.IsSuccess);
        await _userManager.Received(1).DeleteAsync(user);
    }

    #endregion
}
