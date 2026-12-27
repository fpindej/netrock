using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using MyProject.Application.Caching.Constants;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Audit.Dtos;
using MyProject.Application.Features.Email;
using MyProject.Application.Features.Email.Models;
using MyProject.Application.Features.FileStorage;
using MyProject.Application.Identity.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Admin.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Email.Options;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;
using MyProject.Infrastructure.Identity.Services;

namespace MyProject.Component.Tests.Services;

public class AdminServiceTests : IDisposable
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly RoleManager<ApplicationRole> _roleManager;
    private readonly HybridCache _hybridCache;
    private readonly ITemplatedEmailSender _templatedEmailSender;
    private readonly IAuditService _auditService;
    private readonly IFileStorageService _fileStorageService;
    private readonly FakeTimeProvider _timeProvider;
    private readonly CapturingLogger<AdminService> _logger = new();
    private readonly MyProjectDbContext _dbContext;
    private readonly AdminService _sut;

    private readonly Guid _callerId = Guid.NewGuid();
    private readonly Guid _targetId = Guid.NewGuid();

    public AdminServiceTests()
    {
        _userManager = IdentityMockHelpers.CreateMockUserManager();
        _roleManager = IdentityMockHelpers.CreateMockRoleManager();
        _hybridCache = Substitute.For<HybridCache>();
        _templatedEmailSender = Substitute.For<ITemplatedEmailSender>();
        _timeProvider = new FakeTimeProvider(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
        _dbContext = TestDbContextFactory.Create();
        var authOptions = Options.Create(new AuthenticationOptions
        {
            Jwt = new AuthenticationOptions.JwtOptions
            {
                Key = "ThisIsATestSigningKeyThatIsAtLeast64CharactersLongForTestFixtures!",
                Issuer = "test-issuer",
                Audience = "test-audience"
            }
        });
        var emailOptions = Options.Create(new EmailOptions { FrontendBaseUrl = "https://example.com" });
        var emailTokenService = new EmailTokenService(_dbContext, _timeProvider, authOptions);
        _auditService = Substitute.For<IAuditService>();

        _fileStorageService = Substitute.For<IFileStorageService>();

        _createService = resolver => new AdminService(
            _userManager, _roleManager, _dbContext, _hybridCache, _timeProvider,
            _templatedEmailSender, emailTokenService, _auditService,
            resolver,
            new PlatformOperatorGuard(_dbContext),
            _fileStorageService, authOptions, emailOptions, _logger);
        _sut = _createService(new RoleAuthorityResolver(_dbContext));

        // Role assignment and removal stage the (UserId, RoleId) row on the shared context and save it
        // through UserManager.UpdateAsync, so the mock saves like the real store does
        _userManager.UpdateAsync(Arg.Any<ApplicationUser>()).Returns(_ => SaveAndSucceed());
    }

    /// <summary>
    /// Creates the service over the shared fixture with the given role authority resolver.
    /// </summary>
    private readonly Func<IRoleAuthorityResolver, AdminService> _createService;

    /// <summary>
    /// Asserts that the one entry about a role change carries the stored role's ID and not the
    /// role name from the request.
    /// </summary>
    private void AssertRoleLoggedById(Guid roleId)
    {
        var entry = Assert.Single(_logger.Entries, e => e.Message.StartsWith("Role '", StringComparison.Ordinal));
        Assert.Contains(entry.Values, value => value is { Key: "RoleId" } && Equals(value.Value, roleId));
        Assert.DoesNotContain(entry.Values, value => value.Value is "User");
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _userManager.Dispose();
    }

    /// <summary>
    /// Seeds the caller's Admin role assignment (with the given permission claims) into the
    /// database, where the role authority resolver reads it for rank and escalation checks.
    /// The caller is never looked up through <c>UserManager</c>, so it needs no mock.
    /// </summary>
    private ApplicationRole SetupCallerAsAdmin(params string[] heldPermissions) =>
        TestRoles.SeedPlatformAssigned(_dbContext, _callerId, AppRoles.Admin, heldPermissions);

    /// <summary>
    /// Seeds a rank-0 custom platform-operator role (platform scope, <c>GrantsAllPermissions</c>)
    /// and assigns it to the user. This shape is not creatable through the API (scope and
    /// <c>GrantsAllPermissions</c> are seed-only); it exists so tests can put a platform operator
    /// below the caller's rank and exercise the lockout guard branch directly.
    /// </summary>
    private void SeedAssignedPlatformOperatorCustomRole(Guid userId)
    {
        var role = TestRoles.SeedPlatformAssigned(_dbContext, userId, "Root");
        role.Scope = RoleScope.Platform;
        role.GrantsAllPermissions = true;
        _dbContext.SaveChanges();
    }

    /// <summary>
    /// Creates (without persisting) a rank-0 platform-operator custom role named "Owner".
    /// </summary>
    private static ApplicationRole CreatePlatformOperatorOwnerRole()
    {
        var role = TestRoles.CreatePlatform("Owner");
        role.Scope = RoleScope.Platform;
        role.GrantsAllPermissions = true;
        return role;
    }

    /// <summary>The stored User role that <see cref="SetupTargetAsUser"/> assigns to the target.</summary>
    private ApplicationRole _targetUserRole = TestRoles.CreatePlatform(AppRoles.User);

    /// <summary>Saves the shared context, standing in for the real store's <c>UpdateAsync</c>.</summary>
    private IdentityResult SaveAndSucceed()
    {
        _dbContext.SaveChanges();
        return IdentityResult.Success;
    }

    private ApplicationUser SetupTargetAsUser(bool emailConfirmed = true)
    {
        var target = new ApplicationUser { Id = _targetId, UserName = "user@test.com", EmailConfirmed = emailConfirmed };
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(target);
        _targetUserRole = TestRoles.SeedPlatformAssigned(_dbContext, _targetId, AppRoles.User);
        return target;
    }

    #region Request aborted after the commit

    [Fact]
    public async Task AssignRole_RequestAbortedAfterCommit_AuditsAndRotatesTheStamp()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupPersistedTarget();
        _roleManager.FindByNameAsync("User").Returns(TestRoles.CreatePlatform(AppRoles.User));
        using var request = new CancellationTokenSource();
        AbortWhenTheCachedStampIsEvicted(request);

        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("User"), request.Token);

        Assert.True(result.IsSuccess);
        await AssertRoleChangeReceiptAsync(AuditActions.AdminAssignRole, "User");
        await AssertStampRotatedAndEvicted();
    }

    [Fact]
    public async Task RemoveRole_RequestAbortedAfterCommit_AuditsAndRotatesTheStamp()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupPersistedTarget();
        _roleManager.FindByNameAsync("User").Returns(_targetUserRole);
        using var request = new CancellationTokenSource();
        AbortWhenTheCachedStampIsEvicted(request);

        var result = await _sut.RemoveRoleAsync(_callerId, _targetId, "User", request.Token);

        Assert.True(result.IsSuccess);
        await AssertRoleChangeReceiptAsync(AuditActions.AdminRemoveRole, "User");
        await AssertStampRotatedAndEvicted();
    }

    [Fact]
    public async Task AssignRole_StampEvictionThrows_StillAuditsAndEvictsTheUser()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupPersistedTarget();
        _roleManager.FindByNameAsync("User").Returns(TestRoles.CreatePlatform(AppRoles.User));
        _hybridCache.RemoveAsync(CacheKeys.SecurityStamp(_targetId), Arg.Any<CancellationToken>())
            .Returns(_ => throw new InvalidOperationException("simulated cache failure"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("User")));

        await AssertRoleChangeReceiptAsync(AuditActions.AdminAssignRole, "User");
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.User(_targetId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LockUser_RequestAbortedAfterCommit_AuditsAndEmails()
    {
        SetupLockableTarget();
        using var request = new CancellationTokenSource();
        AbortWhenTheCachedStampIsEvicted(request);

        var result = await _sut.LockUserAsync(_callerId, _targetId, request.Token);

        Assert.True(result.IsSuccess);
        Assert.True(request.IsCancellationRequested);
        Assert.Equal(AuditActions.AdminLockUser, Assert.Single(await _dbContext.AuditEvents.ToListAsync()).Action);
        await _templatedEmailSender.Received(1).SendSafeAsync(EmailTemplateNames.AdminLockAccount,
            Arg.Any<AdminLockAccountModel>(), "user@test.com", CancellationToken.None);
    }

    [Fact]
    public async Task UnlockUser_RequestAbortedAfterCommit_StillAuditsAndEvicts()
    {
        SetupLockableTarget();
        using var request = new CancellationTokenSource();
        _hybridCache.RemoveAsync(CacheKeys.User(_targetId), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                request.Cancel();
                return ValueTask.CompletedTask;
            });

        var result = await _sut.UnlockUserAsync(_callerId, _targetId, request.Token);

        Assert.True(result.IsSuccess);
        Assert.True(request.IsCancellationRequested);
        Assert.Equal(AuditActions.AdminUnlockUser, Assert.Single(await _dbContext.AuditEvents.ToListAsync()).Action);
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.User(_targetId), CancellationToken.None);
    }

    [Fact]
    public async Task DeleteUser_RequestAbortedAfterCommit_AuditsAndCleansUp()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
        var target = SetupTargetAsUser();
        target.HasAvatar = true;
        _userManager.DeleteAsync(target).Returns(IdentityResult.Success);
        _fileStorageService.DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        using var request = new CancellationTokenSource();
        AbortWhenTheCachedStampIsEvicted(request);

        var result = await _sut.DeleteUserAsync(_callerId, _targetId, request.Token);

        Assert.True(result.IsSuccess);
        Assert.Equal(AuditActions.AdminDeleteUser, Assert.Single(await _dbContext.AuditEvents.ToListAsync()).Action);
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.SecurityStamp(_targetId), CancellationToken.None);
        await _fileStorageService.Received(1).DeleteAsync($"avatars/{_targetId}.webp", CancellationToken.None);
    }

    [Fact]
    public async Task VerifyEmail_RequestAbortedAfterCommit_Audits()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
        var target = SetupTargetAsUser(emailConfirmed: false);
        _userManager.GenerateEmailConfirmationTokenAsync(target).Returns("token");
        using var request = new CancellationTokenSource();
        _userManager.ConfirmEmailAsync(target, "token").Returns(IdentityResult.Success);
        // Cache eviction follows the commit
        _hybridCache.When(cache => cache.RemoveAsync(CacheKeys.User(_targetId), Arg.Any<CancellationToken>()))
            .Do(_ => request.Cancel());

        var result = await _sut.VerifyEmailAsync(_callerId, _targetId, request.Token);

        Assert.True(result.IsSuccess);
        await AssertAccountChangeReceiptAsync(AuditActions.AdminVerifyEmail);
    }

    [Fact]
    public async Task SendPasswordReset_RequestAbortedAfterSending_Audits()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
        var target = SetupTargetAsUser();
        target.Email = "user@test.com";
        _userManager.GeneratePasswordResetTokenAsync(target).Returns("reset-token");
        using var request = new CancellationTokenSource();
        _templatedEmailSender.SendSafeAsync(Arg.Any<string>(), Arg.Any<AdminResetPasswordModel>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>()).Returns(_ => request.CancelAsync());

        await _sut.SendPasswordResetAsync(_callerId, _targetId, request.Token);

        await AssertAuditedWithoutTheRequestToken(AuditActions.AdminSendPasswordReset);
    }

    /// <summary>
    /// Aborts the request after the commit. Used where a transaction follows the mutation: aborting
    /// inside the mutation would cancel the platform operator re-check and roll the change back.
    /// </summary>
    private void AbortWhenTheCachedStampIsEvicted(CancellationTokenSource request) =>
        _hybridCache.When(cache => cache.RemoveAsync(CacheKeys.SecurityStamp(_targetId), Arg.Any<CancellationToken>()))
            .Do(_ => request.Cancel());

    /// <summary>Sets up the target like <see cref="SetupTargetAsUser"/> and stores its row, so its stamp can rotate.</summary>
    private ApplicationUser SetupPersistedTarget()
    {
        var target = SetupTargetAsUser();
        target.SecurityStamp = "original-stamp";
        _dbContext.Users.Add(target);
        _dbContext.SaveChanges();
        return target;
    }

    /// <summary>
    /// Asserts that the account change committed exactly one audit receipt naming the caller and the target, stored
    /// with the change rather than logged afterwards.
    /// </summary>
    private async Task AssertAccountChangeReceiptAsync(string action)
    {
        var receipt = Assert.Single(await _dbContext.AuditEvents.AsNoTracking().ToListAsync());
        Assert.Equal(action, receipt.Action);
        Assert.Equal(_callerId, receipt.UserId);
        Assert.Equal(AuditTargetTypes.User, receipt.TargetEntityType);
        Assert.Equal(_targetId, receipt.TargetEntityId);
        await _auditService.DidNotReceiveWithAnyArgs().LogAsync(default!);
    }

    private Task AssertAuditedWithoutTheRequestToken(string action) =>
        _auditService.Received(1).LogAsync(action, _callerId, AuditTargetTypes.User, _targetId,
            Arg.Any<string?>(), CancellationToken.None);

    /// <summary>
    /// Asserts that the role change committed exactly one audit receipt naming the caller, the target and the
    /// role, stored with the change rather than logged afterwards.
    /// </summary>
    private async Task AssertRoleChangeReceiptAsync(string action, string roleName, Guid? roleId = null)
    {
        var receipt = Assert.Single(await _dbContext.AuditEvents.AsNoTracking().ToListAsync());
        Assert.Equal(action, receipt.Action);
        Assert.Equal(_callerId, receipt.UserId);
        Assert.Equal(AuditTargetTypes.User, receipt.TargetEntityType);
        Assert.Equal(_targetId, receipt.TargetEntityId);
        Assert.Contains($"\"role\":\"{roleName}\"", receipt.Metadata);
        if (roleId is { } id)
        {
            Assert.Contains(id.ToString(), receipt.Metadata);
        }

        await _auditService.DidNotReceiveWithAnyArgs().LogAsync(default!);
    }

    private async Task AssertStampRotatedAndEvicted()
    {
        var stored = await _dbContext.Users.AsNoTracking().SingleAsync(user => user.Id == _targetId);
        Assert.NotEqual("original-stamp", stored.SecurityStamp);
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.SecurityStamp(_targetId), CancellationToken.None);
    }

    #endregion

    #region AssignRole

    #region Live grant and lock recheck

    // The endpoint checks platform.users.assign_roles when the request arrives. The service checks the stored
    // grant again, so a caller who lost it (or was locked) since then cannot finish the change.

    [Fact]
    public async Task AssignRole_CallerNoLongerHoldsAssignRoles_ReturnsForbiddenWithoutChanges()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
        var target = SetupPersistedTarget();
        var support = SeedRoleResolvableById("Support");

        var result = await _sut.AssignRoleByIdAsync(_callerId, _targetId, support.Id);

        Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await AssertRoleChangeRejectedAsync(target, support.Id, held: false);
    }

    [Fact]
    public async Task RemoveRole_CallerNoLongerHoldsAssignRoles_ReturnsForbiddenWithoutChanges()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
        var target = SetupPersistedTarget();
        _roleManager.FindByNameAsync("User").Returns(_targetUserRole);

        var result = await _sut.RemoveRoleAsync(_callerId, _targetId, "User");

        Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await AssertRoleChangeRejectedAsync(target, _targetUserRole.Id, held: true);
    }

    [Fact]
    public async Task AssignRole_CallerAdministrativelyLocked_ReturnsForbiddenWithoutChanges()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        _dbContext.Add(new AdministrativeLock { UserId = _callerId, LockId = Guid.NewGuid() });
        var target = SetupPersistedTarget();
        var support = SeedRoleResolvableById("Support");

        var result = await _sut.AssignRoleByIdAsync(_callerId, _targetId, support.Id);

        Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await AssertRoleChangeRejectedAsync(target, support.Id, held: false);
    }

    [Fact]
    public async Task RemoveRole_CallerAdministrativelyLocked_ReturnsForbiddenWithoutChanges()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        _dbContext.Add(new AdministrativeLock { UserId = _callerId, LockId = Guid.NewGuid() });
        var target = SetupPersistedTarget();
        _roleManager.FindByNameAsync("User").Returns(_targetUserRole);

        var result = await _sut.RemoveRoleAsync(_callerId, _targetId, "User");

        Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await AssertRoleChangeRejectedAsync(target, _targetUserRole.Id, held: true);
    }

    [Fact]
    public async Task VerifyEmail_CallerNoLongerHoldsManage_ReturnsForbiddenWithoutConfirming()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        var target = SetupTargetAsUser(emailConfirmed: false);

        var result = await _sut.VerifyEmailAsync(_callerId, _targetId);

        Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await _userManager.DidNotReceive().ConfirmEmailAsync(target, Arg.Any<string>());
        await _auditService.DidNotReceiveWithAnyArgs().LogAsync(default!);
    }

    [Fact]
    public async Task SendPasswordReset_CallerNoLongerHoldsManage_ReturnsForbiddenWithoutSending()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        var target = SetupTargetAsUser();

        var result = await _sut.SendPasswordResetAsync(_callerId, _targetId);

        Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await _userManager.DidNotReceive().GeneratePasswordResetTokenAsync(target);
        await _templatedEmailSender.DidNotReceive().SendSafeAsync(
            Arg.Any<string>(), Arg.Any<AdminResetPasswordModel>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _auditService.DidNotReceiveWithAnyArgs().LogAsync(default!);
    }

    /// <summary>
    /// Asserts that a rejected role change left the assignment, the target's stamp and the audit log untouched.
    /// </summary>
    private async Task AssertRoleChangeRejectedAsync(ApplicationUser target, Guid roleId, bool held)
    {
        Assert.Equal(held, await TargetHoldsAsync(roleId));
        await _userManager.DidNotReceive().UpdateAsync(target);
        var stored = await _dbContext.Users.AsNoTracking().SingleAsync(user => user.Id == _targetId);
        Assert.Equal("original-stamp", stored.SecurityStamp);
        Assert.Empty(await _dbContext.AuditEvents.AsNoTracking().ToListAsync());
        await _hybridCache.DidNotReceive().RemoveAsync(CacheKeys.SecurityStamp(_targetId), Arg.Any<CancellationToken>());
    }

    #endregion

    [Fact]
    public async Task AssignRole_Valid_ReturnsSuccess()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();
        var role = TestRoles.CreatePlatform(AppRoles.User);
        _roleManager.FindByNameAsync("User").Returns(role);

        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("User"));

        Assert.True(result.IsSuccess);
        await AssertRoleChangeReceiptAsync(AuditActions.AdminAssignRole, "User", role.Id);
        AssertRoleLoggedById(role.Id);
    }

    [Fact]
    public async Task AssignRole_RoleDoesNotExist_ReturnsFailure()
    {
        _roleManager.FindByNameAsync("NonExistent").Returns((ApplicationRole?)null);

        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("NonExistent"));

        Assert.True(result.IsFailure);
    }

    [Fact]
    public async Task AssignRole_UserNotFound_ReturnsNotFound()
    {
        _roleManager.FindByNameAsync("User").Returns(TestRoles.CreatePlatform(AppRoles.User));
        _userManager.FindByIdAsync(_targetId.ToString()).Returns((ApplicationUser?)null);

        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("User"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.UserNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task AssignRole_HigherRoleThanCaller_ReturnsFailure()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();
        _roleManager.FindByNameAsync("Admin").Returns(TestRoles.CreatePlatform(AppRoles.Admin));

        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("Admin"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.RoleAssignAboveRank, result.Error);
    }

    [Fact]
    public async Task AssignRole_UserAlreadyHasRole_ReturnsFailure()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();
        _roleManager.FindByNameAsync("User").Returns(_targetUserRole);

        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("User"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.RoleAlreadyAssigned, result.Error);
    }

    [Fact]
    public async Task AssignRole_SystemRole_UnverifiedEmail_ReturnsFailure()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        var target = new ApplicationUser { Id = _targetId, UserName = "user@test.com", EmailConfirmed = false };
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(target);
        _roleManager.FindByNameAsync("User").Returns(TestRoles.CreatePlatform(AppRoles.User));

        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("User"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.EmailVerificationRequired, result.Error);
    }

    [Fact]
    public async Task AssignRole_CustomRole_UnverifiedEmail_Succeeds()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        var target = new ApplicationUser { Id = _targetId, UserName = "user@test.com", EmailConfirmed = false };
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(target);
        _roleManager.FindByNameAsync("CustomRole").Returns(new ApplicationRole { Scope = RoleScope.Platform, Id = Guid.NewGuid(), Name = "CustomRole" });

        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("CustomRole"));

        Assert.True(result.IsSuccess);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AssignRole_ChecksTheStampForEveryRole(bool emailConfirmed, bool isSystem)
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        var target = new ApplicationUser { Id = _targetId, UserName = "user@test.com", EmailConfirmed = emailConfirmed };
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(target);
        var role = new ApplicationRole { Scope = RoleScope.Platform, Id = Guid.NewGuid(), Name = "CustomRole", IsSystem = isSystem, ConcurrencyStamp = "original-stamp" };
        _roleManager.FindByNameAsync("CustomRole").Returns(role);

        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("CustomRole"));

        Assert.True(result.IsSuccess);
        Assert.NotEqual("original-stamp", role.ConcurrencyStamp);
    }

    [Fact]
    public async Task AssignRole_RankedCustomRole_UnverifiedEmail_ReturnsFailure()
    {
        // A custom role given a rank carries hierarchy authority, so it needs a verified email
        // like the built-in roles; the stored rank decides, not whether the role is built in
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        var target = new ApplicationUser { Id = _targetId, UserName = "user@test.com", EmailConfirmed = false };
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(target);
        _roleManager.FindByNameAsync("Support").Returns(new ApplicationRole { Scope = RoleScope.Platform, Id = Guid.NewGuid(), Name = "Support", Rank = 150 });

        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("Support"));

        Assert.Equal(ErrorMessages.Admin.EmailVerificationRequired, result.Error);
        await _userManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationUser>());
    }

    [Fact]
    public async Task AssignRole_CustomRoleRankedAtCallerRank_ReturnsFailure()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();
        _roleManager.FindByNameAsync("Support").Returns(new ApplicationRole { Scope = RoleScope.Platform, Id = Guid.NewGuid(), Name = "Support", Rank = 200 });

        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("Support"));

        Assert.Equal(ErrorMessages.Admin.RoleAssignAboveRank, result.Error);
    }

    [Fact]
    public async Task AssignRole_CustomRoleWithUnheldPermissions_ReturnsForbidden()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles, AppPermissions.PlatformUsers.View);
        SetupTargetAsUser();

        var customRole = new ApplicationRole { Scope = RoleScope.Platform, Id = Guid.NewGuid(), Name = "PrivilegedRole" };
        _roleManager.FindByNameAsync("PrivilegedRole").Returns(customRole);
        _roleManager.GetClaimsAsync(customRole).Returns(
            [new Claim(AppPermissions.ClaimType, AppPermissions.PlatformRoles.Manage)]);

        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("PrivilegedRole"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.RoleAssignEscalation, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
    }

    [Fact]
    public async Task AssignRole_CustomRoleWithHeldPermissions_Succeeds()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles, AppPermissions.PlatformUsers.View);
        SetupTargetAsUser();

        var customRole = new ApplicationRole { Scope = RoleScope.Platform, Id = Guid.NewGuid(), Name = "ViewerRole" };
        _roleManager.FindByNameAsync("ViewerRole").Returns(customRole);
        _roleManager.GetClaimsAsync(customRole).Returns(
            [new Claim(AppPermissions.ClaimType, AppPermissions.PlatformUsers.View)]);


        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("ViewerRole"));

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task AssignRole_MultipleCallerRoles_AggregatesPermissions()
    {
        // Caller has Admin (with users.view) + a custom "Ops" role (with roles.manage).
        // Target custom role requires both - should succeed via union of caller permissions.
        TestRoles.SeedPlatformAssigned(_dbContext, _callerId, AppRoles.Admin, AppPermissions.PlatformUsers.View,
            AppPermissions.PlatformUsers.AssignRoles);
        TestRoles.SeedPlatformAssigned(_dbContext, _callerId, "Ops", AppPermissions.PlatformRoles.Manage);

        SetupTargetAsUser();

        var customRole = new ApplicationRole { Scope = RoleScope.Platform, Id = Guid.NewGuid(), Name = "PowerRole" };
        _roleManager.FindByNameAsync("PowerRole").Returns(customRole);
        _roleManager.GetClaimsAsync(customRole).Returns(
        [
            new Claim(AppPermissions.ClaimType, AppPermissions.PlatformUsers.View),
            new Claim(AppPermissions.ClaimType, AppPermissions.PlatformRoles.Manage)
        ]);


        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("PowerRole"));

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task AssignRole_Superuser_CanAssignAnyCustomRole()
    {
        TestRoles.SeedPlatformAssigned(_dbContext, _callerId, AppRoles.Superuser);

        SetupTargetAsUser();

        var customRole = new ApplicationRole { Scope = RoleScope.Platform, Id = Guid.NewGuid(), Name = "PrivilegedRole" };
        _roleManager.FindByNameAsync("PrivilegedRole").Returns(customRole);
        _roleManager.GetClaimsAsync(customRole).Returns(
            [new Claim(AppPermissions.ClaimType, AppPermissions.PlatformRoles.Manage)]);


        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("PrivilegedRole"));

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task AssignRole_SystemRoleWithoutStoredPermissions_Succeeds()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();

        _roleManager.FindByNameAsync("User").Returns(TestRoles.CreatePlatform(AppRoles.User));

        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("User"));

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task AssignRole_SystemRoleWithUnheldPermissions_ReturnsForbidden()
    {
        // Operators can expand a system role's permission set at runtime, so ranked system
        // roles are escalation-checked too: the caller holds no permissions here.
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();

        var userRole = TestRoles.CreatePlatform(AppRoles.User);
        _roleManager.FindByNameAsync("User").Returns(userRole);
        _roleManager.GetClaimsAsync(userRole).Returns(
            [new Claim(AppPermissions.ClaimType, AppPermissions.PlatformRoles.View)]);

        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("User"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.RoleAssignEscalation, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
    }

    [Fact]
    public async Task AssignRole_PlatformOperatorRole_CallerWithoutWildcard_ReturnsForbidden()
    {
        // A platform-operator role has no stored claims; assigning it hands out wildcard access.
        // An admin holding users.assign_roles but not the wildcard must be blocked.
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles, AppPermissions.PlatformUsers.View);
        SetupTargetAsUser();

        var ownerRole = CreatePlatformOperatorOwnerRole();
        _roleManager.FindByNameAsync("Owner").Returns(ownerRole);

        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("Owner"));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.RoleAssignEscalation, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        // The wildcard requirement is synthesized; stored claims are never consulted.
        await _roleManager.DidNotReceive().GetClaimsAsync(Arg.Any<ApplicationRole>());
    }

    [Fact]
    public async Task AssignRole_OperatorRole_CannotBeDelegatedByNameEvenBySuperuser()
    {
        TestRoles.SeedPlatformAssigned(_dbContext, _callerId, AppRoles.Superuser);

        SetupTargetAsUser();

        var ownerRole = CreatePlatformOperatorOwnerRole();
        _roleManager.FindByNameAsync("Owner").Returns(ownerRole);

        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("Owner"));

        Assert.Equal(ErrorMessages.Admin.RoleAssignEscalation, result.Error);
    }

    [Fact]
    public async Task AssignRole_TenantRole_NotFound()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.View);
        SetupTargetAsUser();

        var ownerRole = TestRoles.Create("Owner");
        ownerRole.GrantsAllPermissions = true;
        _roleManager.FindByNameAsync("Owner").Returns(ownerRole);
        _roleManager.GetClaimsAsync(ownerRole).Returns(
            [new Claim(AppPermissions.ClaimType, AppPermissions.PlatformUsers.View)]);

        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("Owner"));

        Assert.Equal(ErrorMessages.Admin.RoleNotFound, result.Error);
    }

    [Fact]
    public async Task AssignRole_PlatformRoleWithInertClaims_DoesNotRequireThem()
    {
        // A tenant permission and an unknown value stored on a platform role grant nothing,
        // so the caller does not need to hold them to assign the role
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles, AppPermissions.PlatformUsers.View);
        SetupTargetAsUser();

        var customRole = new ApplicationRole { Scope = RoleScope.Platform, Id = Guid.NewGuid(), Name = "LegacyRole" };
        _roleManager.FindByNameAsync("LegacyRole").Returns(customRole);
        _roleManager.GetClaimsAsync(customRole).Returns(
        [
            new Claim(AppPermissions.ClaimType, AppPermissions.PlatformUsers.View),
            new Claim(AppPermissions.ClaimType, AppPermissions.Users.Manage),
            new Claim(AppPermissions.ClaimType, "legacy.permission")
        ]);

        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("LegacyRole"));

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task AssignRole_CustomRoleNoPermissions_Succeeds()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();

        var customRole = new ApplicationRole { Scope = RoleScope.Platform, Id = Guid.NewGuid(), Name = "LabelRole" };
        _roleManager.FindByNameAsync("LabelRole").Returns(customRole);
        _roleManager.GetClaimsAsync(customRole).Returns(new List<Claim>());


        var result = await _sut.AssignRoleAsync(_callerId, _targetId, new AssignRoleInput("LabelRole"));

        Assert.True(result.IsSuccess);
    }

    #endregion

    #region RemoveRole

    [Fact]
    public async Task RemoveRole_Valid_ReturnsSuccess()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();
        var role = _targetUserRole;
        _roleManager.FindByNameAsync("User").Returns(_targetUserRole);

        var result = await _sut.RemoveRoleAsync(_callerId, _targetId, "User");

        Assert.True(result.IsSuccess);
        await AssertRoleChangeReceiptAsync(AuditActions.AdminRemoveRole, "User", role.Id);
        AssertRoleLoggedById(role.Id);
    }

    [Fact]
    public async Task RemoveRole_SelfRemoval_ReturnsFailure()
    {
        _roleManager.FindByNameAsync("User").Returns(TestRoles.CreatePlatform(AppRoles.User));
        var user = new ApplicationUser { Id = _callerId, UserName = "self@test.com" };
        _userManager.FindByIdAsync(_callerId.ToString()).Returns(user);

        var result = await _sut.RemoveRoleAsync(_callerId, _callerId, "User");

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.RoleSelfRemove, result.Error);
    }

    [Fact]
    public async Task RemoveRole_RoleAboveCallerRank_ReturnsFailure()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();
        _roleManager.FindByNameAsync("Admin").Returns(TestRoles.CreatePlatform(AppRoles.Admin));

        var result = await _sut.RemoveRoleAsync(_callerId, _targetId, "Admin");

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.RoleRemoveAboveRank, result.Error);
    }

    [Fact]
    public async Task RemoveRole_UserDoesNotHaveRole_ReturnsFailure()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();
        _roleManager.FindByNameAsync("User").Returns(TestRoles.CreatePlatform(AppRoles.User));

        var result = await _sut.RemoveRoleAsync(_callerId, _targetId, "User");

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.RoleNotAssigned, result.Error);
    }

    [Fact]
    public async Task RemoveRole_LastPlatformOperatorHolder_ReturnsFailure()
    {
        // Removing the only assignment of any platform-operator role would lock everyone out.
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();

        var ownerRole = CreatePlatformOperatorOwnerRole();
        _dbContext.Roles.Add(ownerRole);
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { RoleId = ownerRole.Id, UserId = _targetId });
        await _dbContext.SaveChangesAsync();

        _roleManager.FindByNameAsync("Owner").Returns(ownerRole);

        var result = await _sut.RemoveRoleAsync(_callerId, _targetId, "Owner");

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.LastRoleHolder, result.Error);
    }

    [Fact]
    public async Task RemoveRole_PlatformOperatorRole_SecondHolderUnblocksRemoval()
    {
        // A second user holding another platform-operator role satisfies the lockout invariant.
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();

        var ownerRole = CreatePlatformOperatorOwnerRole();
        _dbContext.Roles.Add(ownerRole);
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { RoleId = ownerRole.Id, UserId = _targetId });
        await _dbContext.SaveChangesAsync();
        var secondHolderId = Guid.NewGuid();
        TestUsers.Seed(_dbContext, secondHolderId);
        TestRoles.SeedPlatformAssigned(_dbContext, secondHolderId, AppRoles.Superuser);

        _roleManager.FindByNameAsync("Owner").Returns(ownerRole);

        var result = await _sut.RemoveRoleAsync(_callerId, _targetId, "Owner");

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task RemoveRole_OtherOperatorRemovedDuringRemoval_RecheckFails()
    {
        // Proves the in-transaction recheck is wired: the pre-check passes with two operators,
        // then the other operator disappears while the removal runs.
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        var target = SetupTargetAsUser();

        var ownerRole = CreatePlatformOperatorOwnerRole();
        _dbContext.Roles.Add(ownerRole);
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { RoleId = ownerRole.Id, UserId = _targetId });
        await _dbContext.SaveChangesAsync();
        var otherOperatorId = Guid.NewGuid();
        TestUsers.Seed(_dbContext, otherOperatorId);
        TestRoles.SeedPlatformAssigned(_dbContext, otherOperatorId, AppRoles.Superuser);

        _roleManager.FindByNameAsync("Owner").Returns(ownerRole);
        _userManager.UpdateAsync(target).Returns(_ =>
        {
            _dbContext.UserRoles.RemoveRange(_dbContext.UserRoles.Where(ur => ur.UserId == otherOperatorId));
            return SaveAndSucceed();
        });

        var result = await _sut.RemoveRoleAsync(_callerId, _targetId, "Owner");

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.LastRoleHolder, result.Error);
        // The capture passed and the removal ran, so the failure came from the recheck
        await _userManager.Received(1).UpdateAsync(target);
    }

    [Fact]
    public async Task RemoveRole_PlatformOperatorRole_OnlyOtherHolderPendingInvitation_ReturnsLastRoleHolder()
    {
        // A still-invited operator cannot recover the platform, so it does not unblock the removal
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();

        var ownerRole = CreatePlatformOperatorOwnerRole();
        _dbContext.Roles.Add(ownerRole);
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { RoleId = ownerRole.Id, UserId = _targetId });
        await _dbContext.SaveChangesAsync();
        var invitedId = Guid.NewGuid();
        TestUsers.Seed(_dbContext, invitedId, invitedAt: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        TestRoles.SeedPlatformAssigned(_dbContext, invitedId, AppRoles.Superuser);

        _roleManager.FindByNameAsync("Owner").Returns(ownerRole);

        var result = await _sut.RemoveRoleAsync(_callerId, _targetId, "Owner");

        Assert.Equal(ErrorMessages.Admin.LastRoleHolder, result.Error);
        Assert.True(await TargetHoldsAsync(ownerRole.Id));
        await _userManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationUser>());
    }

    [Fact]
    public async Task RemoveRole_TenantRole_NotFound()
    {
        SetupCallerAsAdmin();
        SetupTargetAsUser();

        var ownerRole = TestRoles.Create("Owner");
        ownerRole.GrantsAllPermissions = true;
        _dbContext.Roles.Add(ownerRole);
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { RoleId = ownerRole.Id, UserId = _targetId });
        await _dbContext.SaveChangesAsync();

        _roleManager.FindByNameAsync("Owner").Returns(ownerRole);

        var result = await _sut.RemoveRoleAsync(_callerId, _targetId, "Owner");

        Assert.Equal(ErrorMessages.Admin.RoleNotFound, result.Error);
    }

    #endregion

    #region AssignRoleById and RemoveRoleById

    /// <summary>Seeds a stored role and makes the role manager resolve it by its id.</summary>
    private ApplicationRole SeedRoleResolvableById(string name, int rank = 0)
    {
        var role = TestRoles.SeedPlatformAssigned(_dbContext, Guid.NewGuid(), name);
        role.Rank = rank;
        _dbContext.SaveChanges();
        _roleManager.FindByIdAsync(role.Id.ToString()).Returns(role);
        return role;
    }

    private Task<bool> TargetHoldsAsync(Guid roleId) =>
        _dbContext.UserRoles.AsNoTracking().AnyAsync(ur => ur.UserId == _targetId && ur.RoleId == roleId);

    [Fact]
    public async Task AssignRoleById_UnknownRoleId_ReturnsNotFoundWithoutWriting()
    {
        SetupCallerAsAdmin();
        SetupTargetAsUser();
        var unknownRoleId = Guid.NewGuid();
        _roleManager.FindByIdAsync(unknownRoleId.ToString()).Returns((ApplicationRole?)null);

        var result = await _sut.AssignRoleByIdAsync(_callerId, _targetId, unknownRoleId);

        Assert.Equal(ErrorMessages.Admin.RoleNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
        await _userManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationUser>());
        await _roleManager.DidNotReceive().FindByNameAsync(Arg.Any<string>());
    }

    [Fact]
    public async Task AssignRoleById_UnknownUser_ReturnsNotFound()
    {
        SetupCallerAsAdmin();
        var role = SeedRoleResolvableById("Support");
        _userManager.FindByIdAsync(_targetId.ToString()).Returns((ApplicationUser?)null);

        var result = await _sut.AssignRoleByIdAsync(_callerId, _targetId, role.Id);

        Assert.Equal(ErrorMessages.Admin.UserNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task AssignRoleById_CustomRole_WritesRowByIdRotatesStampsAndAudits()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        var target = SetupPersistedTarget();
        var role = SeedRoleResolvableById("Support");
        var originalRoleStamp = role.ConcurrencyStamp;

        var result = await _sut.AssignRoleByIdAsync(_callerId, _targetId, role.Id);

        Assert.True(result.IsSuccess);
        Assert.True(await TargetHoldsAsync(role.Id));
        Assert.NotEqual(originalRoleStamp,
            (await _dbContext.Roles.AsNoTracking().SingleAsync(r => r.Id == role.Id)).ConcurrencyStamp);
        await _userManager.Received(1).UpdateAsync(target);
        await _userManager.DidNotReceive().AddToRoleAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
        await _roleManager.DidNotReceive().FindByNameAsync(Arg.Any<string>());
        await AssertRoleChangeReceiptAsync(AuditActions.AdminAssignRole, "Support", role.Id);
        await AssertStampRotatedAndEvicted();
        AssertRoleLoggedById(role.Id);
    }

    [Fact]
    public async Task AssignRoleById_RoleAtCallerRank_ReturnsAboveRankWithoutWriting()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();
        var role = SeedRoleResolvableById("Support", rank: 200);

        var result = await _sut.AssignRoleByIdAsync(_callerId, _targetId, role.Id);

        Assert.Equal(ErrorMessages.Admin.RoleAssignAboveRank, result.Error);
        Assert.False(await TargetHoldsAsync(role.Id));
    }

    [Fact]
    public async Task AssignRoleById_TargetNotOutranked_ReturnsHierarchyInsufficient()
    {
        SetupCallerAsAdmin();
        var target = new ApplicationUser { Id = _targetId, UserName = "peer@test.com", EmailConfirmed = true };
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(target);
        TestRoles.SeedPlatformAssigned(_dbContext, _targetId, AppRoles.Admin);
        var role = SeedRoleResolvableById("Support");

        var result = await _sut.AssignRoleByIdAsync(_callerId, _targetId, role.Id);

        Assert.Equal(ErrorMessages.Admin.HierarchyInsufficient, result.Error);
        Assert.False(await TargetHoldsAsync(role.Id));
    }

    [Fact]
    public async Task AssignRoleById_RoleGrantsUnheldPermission_ReturnsForbiddenEscalation()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles, AppPermissions.PlatformUsers.View);
        SetupTargetAsUser();
        var role = SeedRoleResolvableById("Support");
        _roleManager.GetClaimsAsync(role).Returns(
            [new Claim(AppPermissions.ClaimType, AppPermissions.PlatformUsers.Manage)]);

        var result = await _sut.AssignRoleByIdAsync(_callerId, _targetId, role.Id);

        Assert.Equal(ErrorMessages.Admin.RoleAssignEscalation, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        Assert.False(await TargetHoldsAsync(role.Id));
    }

    [Fact]
    public async Task AssignRoleById_AlreadyHeldById_ReturnsAlreadyAssigned()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();
        _roleManager.FindByIdAsync(_targetUserRole.Id.ToString()).Returns(_targetUserRole);

        var result = await _sut.AssignRoleByIdAsync(_callerId, _targetId, _targetUserRole.Id);

        Assert.Equal(ErrorMessages.Admin.RoleAlreadyAssigned, result.Error);
        await _userManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationUser>());
    }

    [Fact]
    public async Task AssignRoleById_RankedRoleUnverifiedTarget_ReturnsEmailVerificationRequired()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        var target = new ApplicationUser { Id = _targetId, UserName = "user@test.com", EmailConfirmed = false };
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(target);
        var role = SeedRoleResolvableById("Support", rank: 150);

        var result = await _sut.AssignRoleByIdAsync(_callerId, _targetId, role.Id);

        Assert.Equal(ErrorMessages.Admin.EmailVerificationRequired, result.Error);
        Assert.False(await TargetHoldsAsync(role.Id));
    }

    [Fact]
    public async Task AssignRoleById_SameNameAsAnotherRole_AssignsOnlyTheRoleWithThisId()
    {
        // A name lookup could land on either role; the id route writes exactly the one it checked
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();
        var role = SeedRoleResolvableById("Support");
        var namesake = TestRoles.Seed(_dbContext, "Support");

        var result = await _sut.AssignRoleByIdAsync(_callerId, _targetId, role.Id);

        Assert.True(result.IsSuccess);
        Assert.True(await TargetHoldsAsync(role.Id));
        Assert.False(await TargetHoldsAsync(namesake.Id));
    }

    [Fact]
    public async Task AssignRoleById_SaveFails_ReturnsAssignFailedAndLeavesNoStagedRow()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        var target = SetupTargetAsUser();
        var role = SeedRoleResolvableById("Support");
        _userManager.UpdateAsync(target).Returns(IdentityResult.Failed(new IdentityErrorDescriber().ConcurrencyFailure()));

        var result = await _sut.AssignRoleByIdAsync(_callerId, _targetId, role.Id);

        Assert.Equal(ErrorMessages.Admin.RoleAssignFailed, result.Error);
        Assert.DoesNotContain(_dbContext.ChangeTracker.Entries<IdentityUserRole<Guid>>(),
            entry => entry.State == EntityState.Added);
        await _auditService.DidNotReceive().LogAsync(Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<string?>(),
            Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RemoveRoleById_UnknownRoleId_ReturnsNotFound()
    {
        SetupCallerAsAdmin();
        SetupTargetAsUser();
        var unknownRoleId = Guid.NewGuid();
        _roleManager.FindByIdAsync(unknownRoleId.ToString()).Returns((ApplicationRole?)null);

        var result = await _sut.RemoveRoleByIdAsync(_callerId, _targetId, unknownRoleId);

        Assert.Equal(ErrorMessages.Admin.RoleNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
        Assert.True(await TargetHoldsAsync(_targetUserRole.Id));
    }

    [Fact]
    public async Task RemoveRoleById_HeldRole_DeletesOnlyThatRowRotatesStampAndAudits()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        var target = SetupPersistedTarget();
        var support = SeedRoleResolvableById("Support");
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _targetId, RoleId = support.Id });
        await _dbContext.SaveChangesAsync();

        var result = await _sut.RemoveRoleByIdAsync(_callerId, _targetId, support.Id);

        Assert.True(result.IsSuccess);
        Assert.False(await TargetHoldsAsync(support.Id));
        Assert.True(await TargetHoldsAsync(_targetUserRole.Id));
        await _userManager.Received(1).UpdateAsync(target);
        await _userManager.DidNotReceive().RemoveFromRoleAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
        await AssertRoleChangeReceiptAsync(AuditActions.AdminRemoveRole, "Support", support.Id);
        await AssertStampRotatedAndEvicted();
        AssertRoleLoggedById(support.Id);
    }

    [Fact]
    public async Task RemoveRoleById_NotHeld_ReturnsNotAssigned()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();
        var role = SeedRoleResolvableById("Support");

        var result = await _sut.RemoveRoleByIdAsync(_callerId, _targetId, role.Id);

        Assert.Equal(ErrorMessages.Admin.RoleNotAssigned, result.Error);
        await _userManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationUser>());
    }

    [Fact]
    public async Task RemoveRoleById_Self_ReturnsSelfRemove()
    {
        var callerRole = SetupCallerAsAdmin();
        _userManager.FindByIdAsync(_callerId.ToString())
            .Returns(new ApplicationUser { Id = _callerId, UserName = "self@test.com" });
        _roleManager.FindByIdAsync(callerRole.Id.ToString()).Returns(callerRole);

        var result = await _sut.RemoveRoleByIdAsync(_callerId, _callerId, callerRole.Id);

        Assert.Equal(ErrorMessages.Admin.RoleSelfRemove, result.Error);
    }

    [Fact]
    public async Task RemoveRoleById_RoleAtCallerRank_ReturnsAboveRank()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();
        // Checked before membership: a holder of this role would no longer be outranked
        var role = SeedRoleResolvableById("Support", rank: 200);

        var result = await _sut.RemoveRoleByIdAsync(_callerId, _targetId, role.Id);

        Assert.Equal(ErrorMessages.Admin.RoleRemoveAboveRank, result.Error);
        await _userManager.DidNotReceive().UpdateAsync(Arg.Any<ApplicationUser>());
    }

    [Fact]
    public async Task RemoveRoleById_LastPlatformOperatorHolder_ReturnsLastRoleHolder()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();
        var ownerRole = CreatePlatformOperatorOwnerRole();
        _dbContext.Roles.Add(ownerRole);
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { RoleId = ownerRole.Id, UserId = _targetId });
        await _dbContext.SaveChangesAsync();
        _roleManager.FindByIdAsync(ownerRole.Id.ToString()).Returns(ownerRole);

        var result = await _sut.RemoveRoleByIdAsync(_callerId, _targetId, ownerRole.Id);

        Assert.Equal(ErrorMessages.Admin.LastRoleHolder, result.Error);
        Assert.True(await TargetHoldsAsync(ownerRole.Id));
    }

    #endregion

    #region LockUser

    /// <summary>
    /// Seeds an Admin caller holding <c>users.manage</c> (the lock re-checks it from current role data) and a stored
    /// target with the User role, an email and lockout enabled.
    /// </summary>
    private ApplicationUser SetupLockableTarget(bool callerIsPlatformOperator = false)
    {
        if (callerIsPlatformOperator)
        {
            TestRoles.SeedPlatformAssigned(_dbContext, _callerId, AppRoles.Superuser);
        }
        else
        {
            SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
        }

        var target = SetupTargetAsUser();
        target.Email = "user@test.com";
        target.LockoutEnabled = true;
        target.SecurityStamp = "original-stamp";
        _dbContext.Users.Add(target);
        _dbContext.SaveChanges();
        return target;
    }

    private void AddRefreshToken(Guid userId)
    {
        _dbContext.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            Token = Guid.NewGuid().ToString(),
            UserId = userId,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime,
            ExpiredAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(7),
            IsUsed = false,
            IsInvalidated = false
        });
        _dbContext.SaveChanges();
    }

    private async Task AssertNothingAnnouncedAsync()
    {
        Assert.Empty(await _dbContext.AuditEvents.ToListAsync());
        await _auditService.DidNotReceiveWithAnyArgs().LogAsync(default!);
        await _templatedEmailSender.DidNotReceive().SendSafeAsync(
            Arg.Any<string>(), Arg.Any<AdminLockAccountModel>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.DoesNotContain(_logger.Entries, e => e.Message.Contains("has been locked out", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LockUser_Valid_LocksRotatesTheStampAndAudits()
    {
        SetupLockableTarget();

        var result = await _sut.LockUserAsync(_callerId, _targetId);

        Assert.True(result.IsSuccess);
        var stored = await _dbContext.Users.AsNoTracking().SingleAsync(u => u.Id == _targetId);
        Assert.Equal(_timeProvider.GetUtcNow().AddYears(100), stored.LockoutEnd);
        Assert.NotEqual("original-stamp", stored.SecurityStamp);
        Assert.Equal(AuditActions.AdminLockUser, Assert.Single(await _dbContext.AuditEvents.ToListAsync()).Action);
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.SecurityStamp(_targetId), CancellationToken.None);
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.User(_targetId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LockUser_PlatformOperatorCaller_HoldsUsersManageThroughTheWildcard()
    {
        SetupLockableTarget(callerIsPlatformOperator: true);

        var result = await _sut.LockUserAsync(_callerId, _targetId);

        Assert.True(result.IsSuccess);
        Assert.NotNull((await _dbContext.Users.AsNoTracking().SingleAsync(u => u.Id == _targetId)).LockoutEnd);
    }

    [Fact]
    public async Task LockUser_Valid_RevokesRefreshTokensAndChallenges()
    {
        SetupLockableTarget();
        AddRefreshToken(_targetId);
        _dbContext.TwoFactorChallenges.Add(new TwoFactorChallenge
        {
            Id = Guid.NewGuid(),
            Token = "challenge",
            UserId = _targetId,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime,
            ExpiresAt = _timeProvider.GetUtcNow().UtcDateTime.AddMinutes(5)
        });
        await _dbContext.SaveChangesAsync();

        await _sut.LockUserAsync(_callerId, _targetId);

        Assert.True(Assert.Single(await _dbContext.RefreshTokens.AsNoTracking().ToListAsync()).IsInvalidated);
        Assert.True(Assert.Single(await _dbContext.TwoFactorChallenges.AsNoTracking().ToListAsync()).IsUsed);
    }

    [Fact]
    public async Task LockUser_Valid_EmailsTheOwner()
    {
        SetupLockableTarget();

        await _sut.LockUserAsync(_callerId, _targetId);

        await _templatedEmailSender.Received(1).SendSafeAsync(
            EmailTemplateNames.AdminLockAccount,
            Arg.Any<AdminLockAccountModel>(),
            "user@test.com",
            CancellationToken.None);
    }

    [Fact]
    public async Task LockUser_StampEvictionThrowsAfterCommit_StillEmailsAndEvictsTheUser()
    {
        SetupLockableTarget();
        _hybridCache.RemoveAsync(CacheKeys.SecurityStamp(_targetId), Arg.Any<CancellationToken>())
            .Returns(_ => throw new InvalidOperationException("simulated cache failure"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.LockUserAsync(_callerId, _targetId));

        Assert.NotNull((await _dbContext.Users.AsNoTracking().SingleAsync(u => u.Id == _targetId)).LockoutEnd);
        Assert.Equal(AuditActions.AdminLockUser, Assert.Single(await _dbContext.AuditEvents.ToListAsync()).Action);
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.User(_targetId), Arg.Any<CancellationToken>());
        await _templatedEmailSender.Received(1).SendSafeAsync(
            EmailTemplateNames.AdminLockAccount, Arg.Any<AdminLockAccountModel>(), "user@test.com",
            CancellationToken.None);
    }

    [Fact]
    public async Task LockUser_LockoutDisabled_ChangesNothingAndAnnouncesNothing()
    {
        var target = SetupLockableTarget();
        target.LockoutEnabled = false;
        _dbContext.SaveChanges();
        AddRefreshToken(_targetId);

        var result = await _sut.LockUserAsync(_callerId, _targetId);

        Assert.Equal(ErrorMessages.Admin.LockFailed, result.Error);
        var stored = await _dbContext.Users.AsNoTracking().SingleAsync(u => u.Id == _targetId);
        Assert.Null(stored.LockoutEnd);
        Assert.Equal("original-stamp", stored.SecurityStamp);
        Assert.False(Assert.Single(await _dbContext.RefreshTokens.AsNoTracking().ToListAsync()).IsInvalidated);
        await AssertNothingAnnouncedAsync();
    }

    [Fact]
    public async Task LockUser_SoleOperatorBelowTheCallersRank_IsRefusedAndChangesNothing()
    {
        // The operator role was given rank 0, so the rank gate passes and only the operator guard refuses
        SetupLockableTarget();
        SeedAssignedPlatformOperatorCustomRole(_targetId);
        AddRefreshToken(_targetId);

        var result = await _sut.LockUserAsync(_callerId, _targetId);

        Assert.Equal(ErrorMessages.Admin.LastPlatformOperatorCannotLock, result.Error);
        var stored = await _dbContext.Users.AsNoTracking().SingleAsync(u => u.Id == _targetId);
        Assert.Null(stored.LockoutEnd);
        Assert.Equal("original-stamp", stored.SecurityStamp);
        Assert.False((await _dbContext.RefreshTokens.AsNoTracking().SingleAsync()).IsInvalidated);
        await AssertNothingAnnouncedAsync();
    }

    [Fact]
    public async Task LockUser_OperatorWithAnotherEligibleOperator_Locks()
    {
        SetupLockableTarget();
        SeedAssignedPlatformOperatorCustomRole(_targetId);
        var otherId = Guid.NewGuid();
        TestUsers.Seed(_dbContext, otherId);
        TestRoles.SeedPlatformAssigned(_dbContext, otherId, AppRoles.Superuser);

        var result = await _sut.LockUserAsync(_callerId, _targetId);

        Assert.True(result.IsSuccess);
        Assert.NotNull((await _dbContext.Users.AsNoTracking().SingleAsync(u => u.Id == _targetId)).LockoutEnd);
    }

    [Fact]
    public async Task LockUser_CallerLacksUsersManage_ReturnsForbiddenAndChangesNothing()
    {
        SetupCallerAsAdmin();
        var target = SetupTargetAsUser();
        target.LockoutEnabled = true;
        _dbContext.Users.Add(target);
        _dbContext.SaveChanges();

        var result = await _sut.LockUserAsync(_callerId, _targetId);

        Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        Assert.Null((await _dbContext.Users.AsNoTracking().SingleAsync(u => u.Id == _targetId)).LockoutEnd);
        await AssertNothingAnnouncedAsync();
    }

    [Fact]
    public async Task LockUser_SelfLock_ReturnsFailure()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
        _dbContext.Users.Add(new ApplicationUser { Id = _callerId, UserName = "admin@test.com", LockoutEnabled = true });
        _dbContext.SaveChanges();

        var result = await _sut.LockUserAsync(_callerId, _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.LockSelfAction, result.Error);
        Assert.Null((await _dbContext.Users.AsNoTracking().SingleAsync(u => u.Id == _callerId)).LockoutEnd);
    }

    [Fact]
    public async Task LockUser_UserNotFound_ReturnsNotFound()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);

        var result = await _sut.LockUserAsync(_callerId, _targetId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.UserNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task LockUser_InsufficientHierarchy_ReturnsFailure()
    {
        // Caller is User (rank 100), target is Admin (rank 200)
        TestRoles.SeedPlatformAssigned(_dbContext, _callerId, AppRoles.User, AppPermissions.PlatformUsers.Manage);
        _dbContext.Users.Add(new ApplicationUser { Id = _targetId, UserName = "admin@test.com", LockoutEnabled = true });
        TestRoles.SeedPlatformAssigned(_dbContext, _targetId, AppRoles.Admin);

        var result = await _sut.LockUserAsync(_callerId, _targetId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.HierarchyInsufficient, result.Error);
        await AssertNothingAnnouncedAsync();
    }

    #endregion

    #region UnlockUser

    [Fact]
    public async Task UnlockUser_SelfUnlock_PreservesHierarchyError()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
        _dbContext.Users.Add(new ApplicationUser { Id = _callerId, UserName = "admin@test.com" });
        await _dbContext.SaveChangesAsync();

        var result = await _sut.UnlockUserAsync(_callerId, _callerId);

        Assert.Equal(ErrorMessages.Admin.HierarchyInsufficient, result.Error);
        await AssertNothingAnnouncedAsync();
    }

    [Fact]
    public async Task UnlockUser_LockedOperatorBelowCallerRank_RequiresRecovery()
    {
        SetupLockableTarget();
        SeedAssignedPlatformOperatorCustomRole(_targetId);
        var otherId = Guid.NewGuid();
        TestUsers.Seed(_dbContext, otherId);
        TestRoles.SeedPlatformAssigned(_dbContext, otherId, AppRoles.Superuser);
        Assert.True((await _sut.LockUserAsync(_callerId, _targetId)).IsSuccess);
        var incident = await _dbContext.Set<AdministrativeLock>().SingleAsync();

        var result = await _sut.UnlockUserAsync(_callerId, _targetId);

        Assert.Equal(ErrorMessages.Admin.OperatorUnlockRequiresRecovery, result.Error);
        Assert.Equal(incident.LockId, (await _dbContext.Set<AdministrativeLock>().SingleAsync()).LockId);
        Assert.Equal(AuditActions.AdminLockUser, (await _dbContext.AuditEvents.SingleAsync()).Action);
    }

    [Fact]
    public async Task LockedCaller_CannotLockDeleteOrDemote()
    {
        SetupLockableTarget();
        _roleManager.FindByNameAsync("User").Returns(_targetUserRole);
        _dbContext.Add(new AdministrativeLock { UserId = _callerId, LockId = Guid.NewGuid() });
        await _dbContext.SaveChangesAsync();

        var locked = await _sut.LockUserAsync(_callerId, _targetId);
        var deleted = await _sut.DeleteUserAsync(_callerId, _targetId);
        var demoted = await _sut.RemoveRoleAsync(_callerId, _targetId, "User");

        Assert.All(new[] { locked, deleted, demoted }, result =>
        {
            Assert.Equal(ErrorType.Forbidden, result.ErrorType);
            Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        });
        Assert.True(await _dbContext.UserRoles.AnyAsync(r => r.UserId == _targetId));
        await _userManager.DidNotReceive().DeleteAsync(Arg.Any<ApplicationUser>());
        await AssertNothingAnnouncedAsync();
    }

    [Fact]
    public async Task UnlockUser_Valid_ClearsTheIncidentAndFailureCountAndAudits()
    {
        var target = SetupLockableTarget();
        target.AccessFailedCount = 3;
        await _dbContext.SaveChangesAsync();
        Assert.True((await _sut.LockUserAsync(_callerId, _targetId)).IsSuccess);
        var incident = await _dbContext.Set<AdministrativeLock>().SingleAsync();

        var result = await _sut.UnlockUserAsync(_callerId, _targetId);

        Assert.True(result.IsSuccess);
        var stored = await _dbContext.Users.SingleAsync(u => u.Id == _targetId);
        Assert.Null(stored.LockoutEnd);
        Assert.Equal(0, stored.AccessFailedCount);
        Assert.Empty(await _dbContext.Set<AdministrativeLock>().ToListAsync());
        var receipt = await _dbContext.AuditEvents.SingleAsync(e => e.Action == AuditActions.AdminUnlockUser);
        Assert.Equal(_callerId, receipt.UserId);
        Assert.Equal(_targetId, receipt.TargetEntityId);
        Assert.Contains(incident.LockId.ToString(), receipt.Metadata);
    }

    [Fact]
    public async Task UnlockUser_MissingManagePermission_IsRefused()
    {
        SetupCallerAsAdmin();
        SetupPersistedTarget();

        var result = await _sut.UnlockUserAsync(_callerId, _targetId);

        Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        await AssertNothingAnnouncedAsync();
    }

    [Fact]
    public async Task UnlockUser_UserNotFound_ReturnsNotFound()
    {
        _userManager.FindByIdAsync(_targetId.ToString()).Returns((ApplicationUser?)null);

        var result = await _sut.UnlockUserAsync(_callerId, _targetId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.UserNotFound, result.Error);
    }

    #endregion

    #region DeleteUser

    [Fact]
    public async Task DeleteUser_Valid_ReturnsSuccess()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
        var target = SetupTargetAsUser();
        _userManager.DeleteAsync(target).Returns(IdentityResult.Success);

        var result = await _sut.DeleteUserAsync(_callerId, _targetId);

        Assert.True(result.IsSuccess);
        var audit = Assert.Single(await _dbContext.AuditEvents.ToListAsync());
        Assert.Equal(AuditActions.AdminDeleteUser, audit.Action);
        Assert.Equal(_callerId, audit.UserId);
        Assert.Equal(AuditTargetTypes.User, audit.TargetEntityType);
        Assert.Equal(_targetId, audit.TargetEntityId);
    }

    [Fact]
    public async Task DeleteUser_SelfDelete_ReturnsFailure()
    {
        var user = new ApplicationUser { Id = _callerId, UserName = "admin@test.com" };
        _userManager.FindByIdAsync(_callerId.ToString()).Returns(user);

        var result = await _sut.DeleteUserAsync(_callerId, _callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.DeleteSelfAction, result.Error);
    }

    [Fact]
    public async Task DeleteUser_UserNotFound_ReturnsNotFound()
    {
        _userManager.FindByIdAsync(_targetId.ToString()).Returns((ApplicationUser?)null);

        var result = await _sut.DeleteUserAsync(_callerId, _targetId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.UserNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task DeleteUser_LastAdmin_Succeeds()
    {
        // Superuser (rank 300) can delete the last Admin (rank 200) - only platform-operator roles are protected
        TestRoles.SeedPlatformAssigned(_dbContext, _callerId, AppRoles.Superuser);

        var target = new ApplicationUser { Id = _targetId, UserName = "admin@test.com" };
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(target);

        // Only 1 user in Admin role - this should not block deletion (Admin is not a platform-operator role)
        TestRoles.SeedPlatformAssigned(_dbContext, _targetId, AppRoles.Admin);

        _userManager.DeleteAsync(target).Returns(IdentityResult.Success);

        var result = await _sut.DeleteUserAsync(_callerId, _targetId);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task DeleteUser_LastPlatformOperator_ReturnsFailure()
    {
        // Caller is an Admin (rank 200, not an operator); the target is the only holder of a
        // rank-0 platform-operator role, so the hierarchy check passes and the lockout check is
        // what blocks the deletion. Ranks are resolved from the database.
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);

        var target = new ApplicationUser { Id = _targetId, UserName = "target@test.com" };
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(target);
        SeedAssignedPlatformOperatorCustomRole(_targetId);

        var result = await _sut.DeleteUserAsync(_callerId, _targetId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.LastPlatformOperatorCannotDelete, result.Error);
    }

    [Fact]
    public async Task DeleteUser_OnlyHolderOfGrantsAllTenantRole_IsNotGuarded()
    {
        // The grants-all flag is inert on a tenant-scope role, so its only holder is not a
        // platform operator and the lockout guard does not block the deletion
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);

        var target = new ApplicationUser { Id = _targetId, UserName = "target@test.com" };
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(target);
        var role = TestRoles.SeedAssigned(_dbContext, _targetId, "Root");
        role.GrantsAllPermissions = true;
        await _dbContext.SaveChangesAsync();
        _userManager.DeleteAsync(target).Returns(IdentityResult.Success);

        var result = await _sut.DeleteUserAsync(_callerId, _targetId);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task DeleteUser_DeleteFails_LeavesSessionsAndAvatarIntact()
    {
        // Destructive side effects (session revocation, avatar deletion) must only run
        // after a committed delete - a failed delete leaves the user fully intact.
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
        var target = SetupTargetAsUser();
        target.HasAvatar = true;
        _userManager.DeleteAsync(target).Returns(IdentityResult.Failed());

        _dbContext.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            Token = "hashed",
            UserId = _targetId,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime,
            ExpiredAt = _timeProvider.GetUtcNow().UtcDateTime.AddDays(7),
            IsUsed = false,
            IsInvalidated = false
        });
        await _dbContext.SaveChangesAsync();

        var result = await _sut.DeleteUserAsync(_callerId, _targetId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.DeleteFailed, result.Error);
        var token = Assert.Single(_dbContext.RefreshTokens);
        Assert.False(token.IsInvalidated);
        await _fileStorageService.DidNotReceive()
            .DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteUser_PlatformOperatorCustomRoleHolder_SecondHolderUnblocksDeletion()
    {
        // A second platform operator unblocks deleting a platform operator. The caller is a
        // Superuser (the second operator); the target holds a rank-0 platform-operator role so
        // the hierarchy check passes. Ranks are resolved from the database.
        TestUsers.Seed(_dbContext, _callerId);
        TestRoles.SeedPlatformAssigned(_dbContext, _callerId, AppRoles.Superuser);

        var target = new ApplicationUser { Id = _targetId, UserName = "target@test.com" };
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(target);
        SeedAssignedPlatformOperatorCustomRole(_targetId);

        _userManager.DeleteAsync(target).Returns(IdentityResult.Success);

        var result = await _sut.DeleteUserAsync(_callerId, _targetId);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task DeleteUser_OtherOperatorRemovedDuringDelete_RecheckFails()
    {
        // Proves the in-transaction recheck is wired: the pre-check passes with two operators,
        // then the other operator disappears while the delete runs.
        TestUsers.Seed(_dbContext, _callerId);
        TestRoles.SeedPlatformAssigned(_dbContext, _callerId, AppRoles.Superuser);

        var target = new ApplicationUser { Id = _targetId, UserName = "target@test.com" };
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(target);
        SeedAssignedPlatformOperatorCustomRole(_targetId);

        _userManager.DeleteAsync(target).Returns(_ =>
        {
            _dbContext.UserRoles.RemoveRange(_dbContext.UserRoles.Where(ur => ur.UserId == _callerId));
            _dbContext.SaveChanges();
            return Task.FromResult(IdentityResult.Success);
        });

        var result = await _sut.DeleteUserAsync(_callerId, _targetId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.LastPlatformOperatorCannotDelete, result.Error);
        // The capture passed and the delete ran, so the failure came from the recheck
        await _userManager.Received(1).DeleteAsync(target);
    }

    [Fact]
    public async Task DeleteUser_OnlyOtherOperatorUnconfirmed_ReturnsLastPlatformOperatorCannotDelete()
    {
        // The caller outranks the rank-0 operator target through a non-operator role, and the only
        // other operator has an unconfirmed email, so nobody could recover the platform afterwards
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
        var unconfirmedId = Guid.NewGuid();
        TestUsers.Seed(_dbContext, unconfirmedId, emailConfirmed: false);
        TestRoles.SeedPlatformAssigned(_dbContext, unconfirmedId, AppRoles.Superuser);

        var target = new ApplicationUser { Id = _targetId, UserName = "target@test.com" };
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(target);
        SeedAssignedPlatformOperatorCustomRole(_targetId);

        var result = await _sut.DeleteUserAsync(_callerId, _targetId);

        Assert.Equal(ErrorMessages.Admin.LastPlatformOperatorCannotDelete, result.Error);
        await _userManager.DidNotReceive().DeleteAsync(Arg.Any<ApplicationUser>());
    }

    #endregion

    #region GetRolesAsync

    [Fact]
    public async Task GetRoles_ReturnsAllRoles()
    {
        var role1 = new ApplicationRole { Scope = RoleScope.Platform, Id = Guid.NewGuid(), Name = AppRoles.Admin, NormalizedName = "ADMIN" };
        var role2 = new ApplicationRole { Scope = RoleScope.Platform, Id = Guid.NewGuid(), Name = "Custom", NormalizedName = "CUSTOM" };

        _dbContext.Roles.Add(role1);
        _dbContext.Roles.Add(role2);
        await _dbContext.SaveChangesAsync();

        var result = await _sut.GetRolesAsync(_callerId);

        Assert.Equal(2, result.Count);
    }

    [Fact]
    public async Task GetRoles_IdentifiesSystemRoles()
    {
        var adminRole = TestRoles.CreatePlatform(AppRoles.Admin);
        var customRole = new ApplicationRole { Scope = RoleScope.Platform, Id = Guid.NewGuid(), Name = "Custom", NormalizedName = "CUSTOM" };

        _dbContext.Roles.Add(adminRole);
        _dbContext.Roles.Add(customRole);
        await _dbContext.SaveChangesAsync();

        var result = await _sut.GetRolesAsync(_callerId);

        var admin = result.First(r => r.Name == AppRoles.Admin);
        var custom = result.First(r => r.Name == "Custom");
        Assert.True(admin.IsSystem);
        Assert.Equal(200, admin.Rank);
        Assert.Equal(RoleScope.Platform, admin.Scope);
        Assert.False(admin.GrantsAllPermissions);
        Assert.False(custom.IsSystem);
        Assert.Equal(0, custom.Rank);
        Assert.Equal(RoleScope.Platform, custom.Scope);
        Assert.False(custom.GrantsAllPermissions);
    }

    [Fact]
    public async Task GetRoles_ReportsGrantsAllOnlyForPlatformOperatorRoles()
    {
        var superuserRole = TestRoles.CreatePlatform(AppRoles.Superuser);
        var grantsAllTenantRole = TestRoles.Create("Root");
        grantsAllTenantRole.GrantsAllPermissions = true;

        _dbContext.Roles.AddRange(superuserRole, grantsAllTenantRole);
        await _dbContext.SaveChangesAsync();

        var result = await _sut.GetRolesAsync(_callerId);

        var superuser = result.Single(r => r.Name == AppRoles.Superuser);
        Assert.Equal(RoleScope.Platform, superuser.Scope);
        Assert.True(superuser.GrantsAllPermissions);
        Assert.DoesNotContain(result, r => r.Name == "Root");
    }

    [Fact]
    public async Task GetRoles_ReportsOnlyEffectivePermissions()
    {
        // A tenant-scope role drops platform permissions and unknown values; a platform-scope
        // role keeps its platform permissions
        var adminRole = TestRoles.SeedAssigned(_dbContext, Guid.NewGuid(), AppRoles.Admin,
            AppPermissions.PlatformUsers.View, AppPermissions.Jobs.View, "legacy.permission");
        var platformRole = TestRoles.SeedPlatformAssigned(_dbContext, Guid.NewGuid(), "PlatformSupport",
            AppPermissions.Jobs.View);
        platformRole.Scope = RoleScope.Platform;
        await _dbContext.SaveChangesAsync();

        var result = await _sut.GetRolesAsync(_callerId);

        Assert.DoesNotContain(result, r => r.Id == adminRole.Id);
        Assert.Equal([AppPermissions.Jobs.View], result.Single(r => r.Id == platformRole.Id).Permissions);
    }

    [Fact]
    public async Task GetRoles_CountsUsersPerRole()
    {
        var roleId = Guid.NewGuid();
        _dbContext.Roles.Add(new ApplicationRole { Scope = RoleScope.Platform, Id = roleId, Name = "TestRole", NormalizedName = "TESTROLE" });
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { RoleId = roleId, UserId = Guid.NewGuid() });
        _dbContext.UserRoles.Add(new IdentityUserRole<Guid> { RoleId = roleId, UserId = Guid.NewGuid() });
        await _dbContext.SaveChangesAsync();

        var result = await _sut.GetRolesAsync(_callerId);

        var role = Assert.Single(result);
        Assert.Equal(2, role.UserCount);
    }

    [Fact]
    public async Task GetRoles_OrdersByRankDescendingThenByNameOrdinal()
    {
        var superuser = TestRoles.CreatePlatform(AppRoles.Superuser);
        var admin = TestRoles.CreatePlatform(AppRoles.Admin);
        var user = TestRoles.CreatePlatform(AppRoles.User);
        var lowerB = TestRoles.CreatePlatform("b-support");
        var upperZ = TestRoles.CreatePlatform("Zeta");
        var upperA = TestRoles.CreatePlatform("Alpha");
        lowerB.Rank = upperZ.Rank = upperA.Rank = 150;
        _dbContext.Roles.AddRange(user, lowerB, superuser, upperZ, admin, upperA);
        await _dbContext.SaveChangesAsync();

        var result = await _sut.GetRolesAsync(_callerId);

        // Ordinal: upper case sorts before lower case
        Assert.Equal([AppRoles.Superuser, AppRoles.Admin, "Alpha", "Zeta", "b-support", AppRoles.User],
            result.Select(r => r.Name));
    }

    [Fact]
    public async Task GetRoles_ReportsTheCallersAuthorityOverEachRole()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.View, AppPermissions.PlatformRoles.View, AppPermissions.PlatformRoles.Manage);
        var superuser = TestRoles.Seed(_dbContext, AppRoles.Superuser);
        var user = SeedUnassignedRole(AppRoles.User, 100);
        var custom = TestRoles.SeedPlatformAssigned(_dbContext, Guid.NewGuid(), "Auditor",
            AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.ViewPii);

        var result = await _sut.GetRolesAsync(_callerId);

        var su = result.Single(r => r.Id == superuser.Id);
        Assert.Equal(RoleLockReason.RankAboveCaller, su.LockReason);
        Assert.Empty(su.MissingPermissions);
        var admin = result.Single(r => r.Name == AppRoles.Admin);
        Assert.Equal(RoleLockReason.RankEqualsCaller, admin.LockReason);
        Assert.True(admin.HeldByCaller);
        Assert.True(admin.CanEditDescription);
        Assert.False(admin.CanManage);
        var plain = result.Single(r => r.Id == user.Id);
        Assert.True(plain.CanManage);
        Assert.True(plain.CanEditDescription);
        Assert.Null(plain.LockReason);
        var auditor = result.Single(r => r.Id == custom.Id);
        Assert.Equal(RoleLockReason.PermissionsNotHeld, auditor.LockReason);
        Assert.Equal([AppPermissions.PlatformUsers.ViewPii], auditor.MissingPermissions);
    }

    [Fact]
    public async Task GetRoles_ResolvesTheCallerOnce()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformRoles.View);
        foreach (var name in new[] { AppRoles.Superuser, AppRoles.User, "Auditor", "Support" })
        {
            TestRoles.SeedPlatformAssigned(_dbContext, Guid.NewGuid(), name);
        }

        var resolver = new CountingRoleAuthorityResolver(new RoleAuthorityResolver(_dbContext));
        var sut = _createService(resolver);

        var result = await sut.GetRolesAsync(_callerId);

        Assert.Equal(5, result.Count);
        Assert.Equal([_callerId], resolver.ResolvedUserIds);
    }

    /// <summary>Records every user a resolution was asked for, then delegates.</summary>
    private sealed class CountingRoleAuthorityResolver(IRoleAuthorityResolver inner) : IRoleAuthorityResolver
    {
        public List<Guid> ResolvedUserIds { get; } = [];

        public Task<UserAuthority> ResolvePlatformAsync(Guid userId, CancellationToken cancellationToken = default)
        {
            ResolvedUserIds.Add(userId);
            return inner.ResolvePlatformAsync(userId, cancellationToken);
        }
    }

    #endregion

    #region GetUserRoleAssignment

    /// <summary>
    /// Seeds unassigned roles around the built-in ones: Superuser (300), a ranked custom role Lead
    /// (150), Auditor (0, grants users.view_pii) and Support (0, grants users.view).
    /// </summary>
    private void SeedAssignmentCatalog()
    {
        TestRoles.Seed(_dbContext, AppRoles.Superuser);
        SeedUnassignedRole("Lead", 150);
        SeedUnassignedRole("Auditor", 0, AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.ViewPii);
        SeedUnassignedRole("Support", 0, AppPermissions.PlatformUsers.View);
    }

    private ApplicationRole SeedUnassignedRole(string name, int rank, params string[] permissions)
    {
        var role = TestRoles.CreatePlatform(name);
        role.Rank = rank;
        _dbContext.Roles.Add(role);
        foreach (var permission in permissions)
        {
            _dbContext.RoleClaims.Add(new IdentityRoleClaim<Guid>
            {
                RoleId = role.Id,
                ClaimType = AppPermissions.ClaimType,
                ClaimValue = permission
            });
        }

        _dbContext.SaveChanges();
        return role;
    }

    private void SetupTargetWithRoles(params string[] roleNames)
    {
        var target = new ApplicationUser { Id = _targetId, UserName = "user@test.com", EmailConfirmed = true };
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(target);
        foreach (var name in roleNames)
        {
            TestRoles.SeedPlatformAssigned(_dbContext, _targetId, name);
        }
    }

    private void SetupCallerAsSelfTarget()
    {
        var caller = new ApplicationUser { Id = _callerId, UserName = "admin@test.com", EmailConfirmed = true };
        _userManager.FindByIdAsync(_callerId.ToString()).Returns(caller);
    }

    private static readonly string[] AssigningAdminPermissions =
    [
        AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.Manage, AppPermissions.PlatformUsers.AssignRoles,
        AppPermissions.PlatformRoles.View
    ];

    [Fact]
    public async Task GetUserRoleAssignment_UnknownUser_ReturnsNotFound()
    {
        SetupCallerAsAdmin(AssigningAdminPermissions);

        var result = await _sut.GetUserRoleAssignmentAsync(_callerId, Guid.NewGuid());

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.UserNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task GetUserRoleAssignment_CallerOutranks_ReportsEveryRoleWithItsLock()
    {
        var callerRole = SetupCallerAsAdmin(AssigningAdminPermissions);
        SetupTargetAsUser();
        SeedAssignmentCatalog();

        var output = (await _sut.GetUserRoleAssignmentAsync(_callerId, _targetId)).Value;

        Assert.Equal(UserHierarchyRelation.CallerOutranks, output.Relation);
        Assert.Equal(200, output.CallerRank);
        Assert.Equal(100, output.TargetRank);
        Assert.Equal([new RoleReferenceOutput(callerRole.Id, AppRoles.Admin)], output.CallerHighestRoles);
        Assert.Equal(AppRoles.User, Assert.Single(output.TargetHighestRoles).Name);
        Assert.True(output.CanManage);
        Assert.True(output.CanAssignRoles);
        Assert.False(output.CanManageTwoFactor);
        Assert.True(output.CanViewAuditTrail);

        var current = Assert.Single(output.CurrentRoles);
        Assert.Equal((AppRoles.User, 100, true, (RoleAssignmentLockReason?)null),
            (current.Name, current.Rank, current.CanRemove, current.LockReason));

        // Ordered by rank, highest first, then by name (ordinal)
        Assert.Equal([AppRoles.Superuser, AppRoles.Admin, "Lead", "Auditor", "Support"],
            output.AssignableRoles.Select(r => r.Name));
        var byName = output.AssignableRoles.ToDictionary(r => r.Name);
        Assert.Equal(RoleAssignmentLockReason.RankAboveCaller, byName[AppRoles.Superuser].LockReason);
        Assert.Equal(RoleAssignmentLockReason.RankEqualsCaller, byName[AppRoles.Admin].LockReason);
        Assert.True(byName["Lead"].CanAssign);
        Assert.Null(byName["Lead"].LockReason);
        Assert.False(byName["Auditor"].CanAssign);
        Assert.Equal(RoleAssignmentLockReason.PermissionsNotHeld, byName["Auditor"].LockReason);
        Assert.Equal([AppPermissions.PlatformUsers.ViewPii], byName["Auditor"].MissingPermissions);
        Assert.True(byName["Support"].CanAssign);
        Assert.All(output.AssignableRoles.Where(r => r.LockReason != RoleAssignmentLockReason.PermissionsNotHeld),
            r => Assert.Empty(r.MissingPermissions));
    }

    [Fact]
    public async Task GetUserRoleAssignment_Self_LocksEveryRoleWithSelfAssignment()
    {
        SetupCallerAsAdmin(AssigningAdminPermissions);
        SetupCallerAsSelfTarget();
        SeedAssignmentCatalog();

        var output = (await _sut.GetUserRoleAssignmentAsync(_callerId, _callerId)).Value;

        Assert.Equal(UserHierarchyRelation.Self, output.Relation);
        Assert.Equal(output.CallerRank, output.TargetRank);
        Assert.Equal(AppRoles.Admin, Assert.Single(output.CallerHighestRoles).Name);
        Assert.Equal(output.TargetHighestRoles, output.CallerHighestRoles);
        Assert.False(output.CanManage);
        Assert.False(output.CanAssignRoles);
        Assert.True(output.CanViewAuditTrail);
        var current = Assert.Single(output.CurrentRoles);
        Assert.Equal(AppRoles.Admin, current.Name);
        Assert.Equal(RoleAssignmentLockReason.SelfAssignment, current.LockReason);
        Assert.NotEmpty(output.AssignableRoles);
        Assert.All(output.AssignableRoles, r =>
        {
            Assert.False(r.CanAssign);
            Assert.Equal(RoleAssignmentLockReason.SelfAssignment, r.LockReason);
        });
    }

    [Fact]
    public async Task GetUserRoleAssignment_SameRank_LocksWithTargetNotOutranked()
    {
        SetupCallerAsAdmin(AssigningAdminPermissions);
        SetupTargetWithRoles(AppRoles.Admin);
        SeedAssignmentCatalog();

        var output = (await _sut.GetUserRoleAssignmentAsync(_callerId, _targetId)).Value;

        Assert.Equal(UserHierarchyRelation.SameRank, output.Relation);
        Assert.False(output.CanManage);
        Assert.False(output.CanAssignRoles);
        Assert.False(output.CanViewAuditTrail);
        Assert.Equal(RoleAssignmentLockReason.TargetNotOutranked, Assert.Single(output.CurrentRoles).LockReason);
        Assert.All(output.AssignableRoles,
            r => Assert.Equal(RoleAssignmentLockReason.TargetNotOutranked, r.LockReason));
    }

    [Fact]
    public async Task GetUserRoleAssignment_TargetOutranks_ReportsTheTargetsHighestRole()
    {
        SetupCallerAsAdmin(AssigningAdminPermissions);
        SetupTargetWithRoles(AppRoles.Superuser, AppRoles.User);

        var output = (await _sut.GetUserRoleAssignmentAsync(_callerId, _targetId)).Value;

        Assert.Equal(UserHierarchyRelation.TargetOutranks, output.Relation);
        Assert.Equal(300, output.TargetRank);
        Assert.Equal(AppRoles.Superuser, Assert.Single(output.TargetHighestRoles).Name);
        Assert.Equal(AppRoles.Admin, Assert.Single(output.CallerHighestRoles).Name);
        Assert.Equal([AppRoles.Superuser, AppRoles.User], output.CurrentRoles.Select(r => r.Name));
        Assert.All(output.CurrentRoles, r =>
        {
            Assert.False(r.CanRemove);
            Assert.Equal(RoleAssignmentLockReason.TargetNotOutranked, r.LockReason);
        });
    }

    [Fact]
    public async Task GetUserRoleAssignment_TiedHighestRoles_AreAllReportedByNameOrdinal()
    {
        SetupCallerAsAdmin(AssigningAdminPermissions);
        SetupTargetWithRoles("lead", "Mentor");
        foreach (var role in _dbContext.Roles.Where(r => r.Name == "lead" || r.Name == "Mentor"))
        {
            role.Rank = 150;
        }

        await _dbContext.SaveChangesAsync();

        var output = (await _sut.GetUserRoleAssignmentAsync(_callerId, _targetId)).Value;

        Assert.Equal(150, output.TargetRank);
        Assert.Equal(["Mentor", "lead"], output.TargetHighestRoles.Select(r => r.Name));
    }

    [Fact]
    public async Task GetUserRoleAssignment_TiedCallerHighestRoles_AreAllReportedByNameOrdinal()
    {
        SetupCallerAsAdmin(AssigningAdminPermissions);
        foreach (var name in new[] { "ops", "Lead" })
        {
            TestRoles.SeedPlatformAssigned(_dbContext, _callerId, name).Rank = 200;
        }

        await _dbContext.SaveChangesAsync();
        SetupTargetAsUser();

        var output = (await _sut.GetUserRoleAssignmentAsync(_callerId, _targetId)).Value;

        Assert.Equal(200, output.CallerRank);
        Assert.Equal([AppRoles.Admin, "Lead", "ops"], output.CallerHighestRoles.Select(r => r.Name));
    }

    [Fact]
    public async Task GetUserRoleAssignment_CallerHighestRoles_AreMatchedByIdNeverByName()
    {
        // Unassigned roles at the caller's rank, one sharing the held role's name, never show
        var callerRole = SetupCallerAsAdmin(AssigningAdminPermissions);
        TestRoles.Seed(_dbContext, AppRoles.Admin);
        SeedUnassignedRole("Twin", 200);
        SetupTargetAsUser();

        var output = (await _sut.GetUserRoleAssignmentAsync(_callerId, _targetId)).Value;

        Assert.Equal([new RoleReferenceOutput(callerRole.Id, AppRoles.Admin)], output.CallerHighestRoles);
    }

    [Fact]
    public async Task GetUserRoleAssignment_WithoutAssignRoles_ListsNoAssignableRolesAndLocksCurrentOnes()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.View);
        SetupTargetAsUser();
        SeedAssignmentCatalog();

        var output = (await _sut.GetUserRoleAssignmentAsync(_callerId, _targetId)).Value;

        // Outranking alone grants none of the actions: each needs its permission
        Assert.Equal(UserHierarchyRelation.CallerOutranks, output.Relation);
        Assert.False(output.CanManage);
        Assert.False(output.CanAssignRoles);
        Assert.False(output.CanManageTwoFactor);
        Assert.True(output.CanViewAuditTrail);
        Assert.Empty(output.AssignableRoles);
        var current = Assert.Single(output.CurrentRoles);
        Assert.False(current.CanRemove);
        Assert.Equal(RoleAssignmentLockReason.AssignRolesNotHeld, current.LockReason);
    }

    [Fact]
    public async Task GetUserRoleAssignment_WithoutRolesView_KeepsTheReasonButListsNoMissingPermissions()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.AssignRoles);
        SetupTargetAsUser();
        SeedAssignmentCatalog();

        var output = (await _sut.GetUserRoleAssignmentAsync(_callerId, _targetId)).Value;

        var auditor = output.AssignableRoles.Single(r => r.Name == "Auditor");
        Assert.Equal(RoleAssignmentLockReason.PermissionsNotHeld, auditor.LockReason);
        Assert.Empty(auditor.MissingPermissions);
        // Support grants users.view, which the caller holds
        Assert.True(output.AssignableRoles.Single(r => r.Name == "Support").CanAssign);
    }

    [Fact]
    public async Task GetUserRoleAssignment_UnverifiedTarget_LocksOnlyRankedRoles()
    {
        SetupCallerAsAdmin(AssigningAdminPermissions);
        SetupTargetAsUser(emailConfirmed: false);
        SeedAssignmentCatalog();

        var output = (await _sut.GetUserRoleAssignmentAsync(_callerId, _targetId)).Value;

        var lead = output.AssignableRoles.Single(r => r.Name == "Lead");
        Assert.False(lead.CanAssign);
        Assert.Equal(RoleAssignmentLockReason.EmailNotVerified, lead.LockReason);
        Assert.True(output.AssignableRoles.Single(r => r.Name == "Support").CanAssign);
        // Escalation is checked before the email
        Assert.Equal(RoleAssignmentLockReason.PermissionsNotHeld,
            output.AssignableRoles.Single(r => r.Name == "Auditor").LockReason);
    }

    [Fact]
    public async Task GetUserRoleAssignment_PlatformOperatorRoleBelowTheTopRank_RequiresTheWildcard()
    {
        SetupCallerAsAdmin(AssigningAdminPermissions);
        SetupTargetAsUser();
        var owner = CreatePlatformOperatorOwnerRole();
        _dbContext.Roles.Add(owner);
        await _dbContext.SaveChangesAsync();

        var output = (await _sut.GetUserRoleAssignmentAsync(_callerId, _targetId)).Value;

        // The role grants everything, so the lock lists nothing (the wildcard is never listed)
        var listed = output.AssignableRoles.Single(r => r.Id == owner.Id);
        Assert.False(listed.CanAssign);
        Assert.Equal(RoleAssignmentLockReason.PermissionsNotHeld, listed.LockReason);
        Assert.Empty(listed.MissingPermissions);
    }

    [Fact]
    public async Task GetUserRoleAssignment_SuperuserCaller_CanNeverAssignSuperuser()
    {
        TestRoles.SeedPlatformAssigned(_dbContext, _callerId, AppRoles.Superuser);
        SetupTargetAsUser();
        SeedUnassignedRole("Lead", 150);

        var output = (await _sut.GetUserRoleAssignmentAsync(_callerId, _targetId)).Value;

        var superuser = output.AssignableRoles.Single(r => r.Name == AppRoles.Superuser);
        Assert.False(superuser.CanAssign);
        Assert.Equal(RoleAssignmentLockReason.RankEqualsCaller, superuser.LockReason);
        Assert.True(output.AssignableRoles.Single(r => r.Name == "Lead").CanAssign);
        Assert.True(output.CanManageTwoFactor);
    }

    [Fact]
    public async Task GetUserRoleAssignment_TenantScope_FailsClosed()
    {
        TestRoles.SeedAssigned(_dbContext, _callerId, AppRoles.Admin, AssigningAdminPermissions);
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(new ApplicationUser { Id = _targetId });
        TestRoles.SeedAssigned(_dbContext, _targetId, AppRoles.User);
        var output = (await _sut.GetUserRoleAssignmentAsync(_callerId, _targetId)).Value;

        Assert.Equal(UserHierarchyRelation.SameRank, output.Relation);
        Assert.Equal((0, 0), (output.CallerRank, output.TargetRank));
        Assert.Empty(output.CallerHighestRoles);
        Assert.Empty(output.TargetHighestRoles);
        Assert.Empty(output.CurrentRoles);
        Assert.Empty(output.AssignableRoles);
        Assert.False(output.CanManage || output.CanAssignRoles || output.CanManageTwoFactor
                     || output.CanViewAuditTrail);
    }

    [Fact]
    public async Task GetUserRoleAssignment_ResolvesTheCallerAndTheTargetOnce()
    {
        SetupCallerAsAdmin(AssigningAdminPermissions);
        SetupTargetAsUser();
        SeedAssignmentCatalog();
        var resolver = new CountingRoleAuthorityResolver(new RoleAuthorityResolver(_dbContext));
        var sut = _createService(resolver);

        var result = await sut.GetUserRoleAssignmentAsync(_callerId, _targetId);

        Assert.True(result.IsSuccess);
        Assert.Equal([_callerId, _targetId], resolver.ResolvedUserIds);
    }

    #endregion

    #region VerifyEmail

    [Fact]
    public async Task VerifyEmail_Valid_ReturnsSuccess()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
        var target = SetupTargetAsUser();
        target.EmailConfirmed = false;
        _userManager.GenerateEmailConfirmationTokenAsync(target).Returns("token");
        _userManager.ConfirmEmailAsync(target, "token").Returns(IdentityResult.Success);

        var result = await _sut.VerifyEmailAsync(_callerId, _targetId);

        Assert.True(result.IsSuccess);
        await AssertAccountChangeReceiptAsync(AuditActions.AdminVerifyEmail);
    }

    [Fact]
    public async Task VerifyEmail_UserNotFound_ReturnsNotFound()
    {
        _userManager.FindByIdAsync(_targetId.ToString()).Returns((ApplicationUser?)null);

        var result = await _sut.VerifyEmailAsync(_callerId, _targetId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.UserNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task VerifyEmail_AlreadyVerified_ReturnsFailure()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
        var target = SetupTargetAsUser();
        target.EmailConfirmed = true;

        var result = await _sut.VerifyEmailAsync(_callerId, _targetId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Auth.EmailAlreadyVerified, result.Error);
    }

    [Fact]
    public async Task VerifyEmail_InsufficientHierarchy_ReturnsFailure()
    {
        // Caller is User (rank 100), target is Admin (rank 200)
        TestRoles.SeedPlatformAssigned(_dbContext, _callerId, AppRoles.User);

        var target = new ApplicationUser { Id = _targetId, UserName = "admin@test.com", EmailConfirmed = false };
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(target);
        TestRoles.SeedPlatformAssigned(_dbContext, _targetId, AppRoles.Admin);

        var result = await _sut.VerifyEmailAsync(_callerId, _targetId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.HierarchyInsufficient, result.Error);
    }

    #endregion

    #region SendPasswordReset

    [Fact]
    public async Task SendPasswordReset_Valid_ReturnsSuccess()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
        var target = SetupTargetAsUser();
        target.Email = "user@test.com";
        _userManager.GeneratePasswordResetTokenAsync(target).Returns("reset-token");

        var result = await _sut.SendPasswordResetAsync(_callerId, _targetId);

        Assert.True(result.IsSuccess);
        await _auditService.Received(1).LogAsync(
            AuditActions.AdminSendPasswordReset,
            userId: _callerId,
            targetEntityType: "User",
            targetEntityId: _targetId,
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());
        await _templatedEmailSender.Received(1).SendSafeAsync(
            "admin-reset-password",
            Arg.Is<AdminResetPasswordModel>(m =>
                m.ResetUrl.Contains("https://example.com/reset-password?token=") &&
                !m.ResetUrl.Contains("email=")),
            "user@test.com",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SendPasswordReset_CreatesOpaqueEmailToken()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
        var target = SetupTargetAsUser();
        target.Email = "user@test.com";
        _userManager.GeneratePasswordResetTokenAsync(target).Returns("reset-token");

        await _sut.SendPasswordResetAsync(_callerId, _targetId);

        var emailToken = Assert.Single(_dbContext.EmailTokens);
        Assert.Equal(_targetId, emailToken.UserId);
        Assert.Equal(EmailTokenPurpose.PasswordReset, emailToken.Purpose);
        Assert.Equal("reset-token", emailToken.IdentityToken);
        Assert.False(emailToken.IsUsed);
    }

    [Fact]
    public async Task SendPasswordReset_UserNotFound_ReturnsNotFound()
    {
        _userManager.FindByIdAsync(_targetId.ToString()).Returns((ApplicationUser?)null);

        var result = await _sut.SendPasswordResetAsync(_callerId, _targetId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.UserNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task SendPasswordReset_InsufficientHierarchy_ReturnsFailure()
    {
        // Caller is User (rank 100), target is Admin (rank 200)
        TestRoles.SeedPlatformAssigned(_dbContext, _callerId, AppRoles.User);

        var target = new ApplicationUser { Id = _targetId, UserName = "admin@test.com" };
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(target);
        TestRoles.SeedPlatformAssigned(_dbContext, _targetId, AppRoles.Admin);

        var result = await _sut.SendPasswordResetAsync(_callerId, _targetId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.HierarchyInsufficient, result.Error);
    }

    #endregion

    #region CreateUser

    [Fact]
    public async Task CreateUser_Valid_ReturnsUserId()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
        var newUserId = Guid.NewGuid();
        _userManager.FindByEmailAsync("new@test.com").Returns((ApplicationUser?)null);
        _userManager.CreateAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>())
            .Returns(callInfo =>
            {
                callInfo.Arg<ApplicationUser>().Id = newUserId;
                return IdentityResult.Success;
            });
        _userManager.GeneratePasswordResetTokenAsync(Arg.Any<ApplicationUser>())
            .Returns("reset-token");

        var result = await _sut.CreateUserAsync(_callerId, new CreateUserInput("new@test.com", "John", "Doe"));

        Assert.True(result.IsSuccess);
        Assert.Equal(newUserId, result.Value);
        // A new account holds no global role by default
        await _userManager.DidNotReceive().AddToRoleAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
        await _userManager.DidNotReceive().AddToRolesAsync(Arg.Any<ApplicationUser>(), Arg.Any<IEnumerable<string>>());
        await _auditService.Received(1).LogAsync(
            AuditActions.AdminCreateUser,
            userId: _callerId,
            targetEntityType: "User",
            targetEntityId: newUserId,
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());
        await _templatedEmailSender.Received(1).SendSafeAsync(
            "invitation",
            Arg.Any<InvitationModel>(),
            "new@test.com",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateUser_DuplicateEmail_ReturnsFailure()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
        _userManager.FindByEmailAsync("existing@test.com")
            .Returns(new ApplicationUser { Id = Guid.NewGuid(), Email = "existing@test.com" });

        var result = await _sut.CreateUserAsync(_callerId, new CreateUserInput("existing@test.com", null, null));

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.EmailAlreadyRegistered, result.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateUser_CallerLockedOrWithoutManage_ReturnsForbiddenBeforeTheEmailLookup(bool locked)
    {
        if (locked)
        {
            SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
            _dbContext.Add(new AdministrativeLock { UserId = _callerId, LockId = Guid.NewGuid() });
            await _dbContext.SaveChangesAsync();
        }
        else
        {
            SetupCallerAsAdmin(AppPermissions.PlatformUsers.View);
        }

        var result = await _sut.CreateUserAsync(_callerId, new CreateUserInput("existing@test.com", null, null));

        Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await _userManager.DidNotReceiveWithAnyArgs().FindByEmailAsync(default!);
        await _userManager.DidNotReceiveWithAnyArgs().CreateAsync(default!, default!);
        await _auditService.DidNotReceiveWithAnyArgs().LogAsync(default!);
    }

    [Fact]
    public async Task CreateUser_CreateFails_ReturnsFailureWithoutSideEffects()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
        _userManager.FindByEmailAsync("new@test.com").Returns((ApplicationUser?)null);
        _userManager.CreateAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>())
            .Returns(IdentityResult.Failed(new IdentityError { Code = "CreateError" }));

        var result = await _sut.CreateUserAsync(_callerId, new CreateUserInput("new@test.com", null, null));

        Assert.Equal(ErrorMessages.Admin.CreateUserFailed, result.Error);
        Assert.Equal(ErrorType.Validation, result.ErrorType);
        Assert.Empty(_dbContext.EmailTokens);
        await _templatedEmailSender.DidNotReceiveWithAnyArgs()
            .SendSafeAsync<InvitationModel>(default!, default!, default!, default);
        await _auditService.DidNotReceiveWithAnyArgs().LogAsync(default!);
    }

    [Fact]
    public async Task CreateUser_SendsInvitationEmail_WithOpaqueToken()
    {
        SetupCallerAsAdmin(AppPermissions.PlatformUsers.Manage);
        _userManager.FindByEmailAsync("invite@test.com").Returns((ApplicationUser?)null);
        _userManager.CreateAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>())
            .Returns(IdentityResult.Success);
        _userManager.GeneratePasswordResetTokenAsync(Arg.Any<ApplicationUser>())
            .Returns("reset-token");

        await _sut.CreateUserAsync(_callerId, new CreateUserInput("invite@test.com", null, null));

        await _templatedEmailSender.Received(1).SendSafeAsync(
            "invitation",
            Arg.Is<InvitationModel>(m =>
                m.SetPasswordUrl.Contains("https://example.com/reset-password?token=") &&
                m.SetPasswordUrl.Contains("&invited=1") &&
                !m.SetPasswordUrl.Contains("email=")),
            "invite@test.com",
            Arg.Any<CancellationToken>());

        var emailToken = Assert.Single(_dbContext.EmailTokens);
        Assert.Equal(EmailTokenPurpose.PasswordReset, emailToken.Purpose);
        Assert.Equal("reset-token", emailToken.IdentityToken);
    }

    #endregion

    #region GetUserById

    [Fact]
    public async Task GetUserById_Found_ReturnsSuccess()
    {
        var user = new ApplicationUser
        {
            Id = _targetId,
            UserName = "user@test.com",
            Email = "user@test.com",
            FirstName = "John",
            LastName = "Doe"
        };
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(user);

        var result = await _sut.GetUserByIdAsync(_targetId);

        Assert.True(result.IsSuccess);
        Assert.Equal("user@test.com", result.Value.UserName);
        Assert.Equal("John", result.Value.FirstName);
    }

    [Theory]
    [InlineData(true, RoleScope.Platform, true, false, true)]
    [InlineData(true, RoleScope.Platform, false, false, false)]
    [InlineData(true, RoleScope.Tenant, true, false, false)]
    [InlineData(false, RoleScope.Platform, true, true, false)]
    [InlineData(false, RoleScope.Platform, true, false, false)]
    public async Task GetUserById_OperatorRecoveryFlag_RequiresAdministrativeLockAndOperatorRole(
        bool administrativelyLocked, RoleScope scope, bool grantsAll, bool throttled, bool expected)
    {
        // Unconfirmed, with no lock receipt or ownership revocation: incomplete evidence does not clear the flag.
        var user = new ApplicationUser { Id = _targetId, UserName = "user@test.com", EmailConfirmed = false };
        if (throttled)
        {
            user.LockoutEnabled = true;
            user.LockoutEnd = _timeProvider.GetUtcNow().AddMinutes(5);
        }

        var role = TestRoles.SeedPlatformAssigned(_dbContext, _targetId, "Owner");
        role.Scope = scope;
        role.GrantsAllPermissions = grantsAll;
        TestRoles.SeedPlatformAssigned(_dbContext, _targetId, AppRoles.User);
        if (administrativelyLocked)
        {
            _dbContext.Add(new AdministrativeLock { UserId = _targetId, LockId = Guid.NewGuid() });
        }

        await _dbContext.SaveChangesAsync();
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(user);

        var result = await _sut.GetUserByIdAsync(_targetId);

        Assert.True(result.IsSuccess);
        Assert.Equal(administrativelyLocked || throttled, result.Value.IsLockedOut);
        Assert.Equal(expected, result.Value.RequiresOperatorRecovery);
    }

    [Fact]
    public async Task GetUserById_NotFound_ReturnsNotFound()
    {
        _userManager.FindByIdAsync(_targetId.ToString()).Returns((ApplicationUser?)null);

        var result = await _sut.GetUserByIdAsync(_targetId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.UserNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    #endregion

    #region GetUserAuditTrail

    /// <summary>Stubs the audit query for <paramref name="userId"/> and returns the stubbed page.</summary>
    private AuditEventListOutput SetupAuditEvents(Guid userId)
    {
        var events = new AuditEventListOutput([], 0, 1, 10);
        _auditService.GetUserAuditEventsAsync(userId, 1, 10, Arg.Any<CancellationToken>())
            .Returns(events);
        return events;
    }

    [Fact]
    public async Task GetUserAuditTrail_Self_ReturnsEventsWithoutHierarchyCheck()
    {
        // Rank 0 caller reading their own trail: hierarchy would fail, self is allowed
        var caller = new ApplicationUser { Id = _callerId, UserName = "self@test.com" };
        _userManager.FindByIdAsync(_callerId.ToString()).Returns(caller);
        SetupAuditEvents(_callerId);

        var result = await _sut.GetUserAuditTrailAsync(_callerId, _callerId, 1, 10);

        Assert.True(result.IsSuccess);
        await _auditService.Received(1).GetUserAuditEventsAsync(_callerId, 1, 10, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetUserAuditTrail_LowerRankTarget_ReturnsEvents()
    {
        SetupCallerAsAdmin();
        SetupTargetAsUser();
        var targetEvents = SetupAuditEvents(_targetId);

        var result = await _sut.GetUserAuditTrailAsync(_callerId, _targetId, 1, 10);

        // The target's trail is queried, never the caller's
        Assert.True(result.IsSuccess);
        Assert.Same(targetEvents, result.Value);
        await _auditService.Received(1).GetUserAuditEventsAsync(_targetId, 1, 10, Arg.Any<CancellationToken>());
        await _auditService.DidNotReceive().GetUserAuditEventsAsync(_callerId, Arg.Any<int>(), Arg.Any<int>(),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(AppRoles.User, true)]
    [InlineData(AppRoles.Admin, false)]
    public async Task GetUserAuditTrail_RankedCustomRoleCaller_OutranksOnlyLowerTargets(string targetRole,
        bool expectedAllowed)
    {
        // A support role ranked between User and Admin: every account also holds User, so only a
        // stored rank above 100 lets its holders read a plain user's trail
        TestRoles.SeedPlatformAssigned(_dbContext, _callerId, AppRoles.User);
        var support = TestRoles.SeedPlatformAssigned(_dbContext, _callerId, "Support", AppPermissions.PlatformUsers.View);
        support.Rank = 150;
        await _dbContext.SaveChangesAsync();
        var target = new ApplicationUser { Id = _targetId, UserName = "target@test.com" };
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(target);
        TestRoles.SeedPlatformAssigned(_dbContext, _targetId, targetRole);
        SetupAuditEvents(_targetId);

        var result = await _sut.GetUserAuditTrailAsync(_callerId, _targetId, 1, 10);

        Assert.Equal(expectedAllowed, result.IsSuccess);
        if (!expectedAllowed)
        {
            Assert.Equal(ErrorMessages.Admin.HierarchyInsufficient, result.Error);
        }
    }

    [Theory]
    [InlineData(AppRoles.Admin)]
    [InlineData(AppRoles.Superuser)]
    public async Task GetUserAuditTrail_EqualOrHigherRankTarget_ReturnsForbidden(string targetRole)
    {
        SetupCallerAsAdmin();
        var target = new ApplicationUser { Id = _targetId, UserName = "peer@test.com" };
        _userManager.FindByIdAsync(_targetId.ToString()).Returns(target);
        TestRoles.SeedPlatformAssigned(_dbContext, _targetId, targetRole);

        var result = await _sut.GetUserAuditTrailAsync(_callerId, _targetId, 1, 10);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.HierarchyInsufficient, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        await _auditService.DidNotReceive().GetUserAuditEventsAsync(
            Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetUserAuditTrail_UnknownOrDeletedUser_ReturnsNotFound()
    {
        _userManager.FindByIdAsync(_targetId.ToString()).Returns((ApplicationUser?)null);

        var result = await _sut.GetUserAuditTrailAsync(_callerId, _targetId, 1, 10);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Admin.UserNotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
        await _auditService.DidNotReceive().GetUserAuditEventsAsync(
            Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetUserAuditTrail_SelfWhenUserNoLongerExists_ReturnsNotFound()
    {
        // Existence is checked before the self shortcut
        _userManager.FindByIdAsync(_callerId.ToString()).Returns((ApplicationUser?)null);

        var result = await _sut.GetUserAuditTrailAsync(_callerId, _callerId, 1, 10);

        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    #endregion
}
