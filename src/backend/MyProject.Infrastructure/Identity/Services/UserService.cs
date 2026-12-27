using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using MyProject.Application.Caching.Constants;
using MyProject.Application.Cookies;
using MyProject.Application.Cookies.Constants;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Avatar;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Application.Features.FileStorage;
using MyProject.Application.Features.FileStorage.Dtos;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Identity.Dtos;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// Identity-backed implementation of <see cref="IUserService"/> with HybridCache caching.
/// <para>
/// The current user's roles and permissions are account-level: only platform authority, resolved by
/// <see cref="IRoleAuthorityResolver.ResolvePlatformAsync"/> from the database on every call. Tenant-scope roles,
/// their permissions, the wildcard and workspace grants never appear in them.
/// </para>
/// </summary>
internal sealed class UserService(
    UserManager<ApplicationUser> userManager,
    IUserContext userContext,
    HybridCache hybridCache,
    MyProjectDbContext dbContext,
    ICookieService cookieService,
    IAuditService auditService,
    IFileStorageService fileStorageService,
    IImageProcessingService imageProcessingService,
    IRoleAuthorityResolver roleAuthorityResolver,
    IPlatformOperatorGuard platformOperatorGuard,
    TimeProvider timeProvider,
    ILogger<UserService> logger) : IUserService
{
    private static readonly HybridCacheEntryOptions UserCacheOptions = new()
    {
        Expiration = TimeSpan.FromMinutes(1)
    };

    /// <inheritdoc />
    public async Task<Result<UserOutput>> GetCurrentUserAsync(CancellationToken cancellationToken = default)
    {
        var userId = userContext.UserId;

        if (!userId.HasValue)
        {
            return Result<UserOutput>.Failure(ErrorMessages.User.NotAuthenticated, ErrorType.Unauthorized);
        }

        // Only stable account data is cached. Platform roles and permissions are read from the database on
        // every call, so an entry warmed or left by any replica, under any earlier shape, can never serve
        // authority that was revoked since.
        var account = await hybridCache.GetOrCreateAsync<CachedUserAccount?>(
            CacheKeys.User(userId.Value),
            async _ =>
            {
                var user = await userManager.FindByIdAsync(userId.Value.ToString());

                if (user is null)
                {
                    return null;
                }

                var logins = await userManager.GetLoginsAsync(user);
                var hasPassword = await userManager.HasPasswordAsync(user);

                return CachedUserAccount.From(user, logins, hasPassword);
            },
            UserCacheOptions,
            cancellationToken: cancellationToken);

        if (account is null)
        {
            return Result<UserOutput>.Failure(ErrorMessages.User.NotFound);
        }

        var authority = await roleAuthorityResolver.ResolvePlatformAsync(account.Id, cancellationToken);

        return Result<UserOutput>.Success(ToOutput(account, authority));
    }

    /// <inheritdoc />
    public async Task<Result<UserOutput>> UpdateProfileAsync(UpdateProfileInput input, CancellationToken cancellationToken = default)
    {
        var userId = userContext.UserId;

        if (!userId.HasValue)
        {
            return Result<UserOutput>.Failure(ErrorMessages.User.NotAuthenticated, ErrorType.Unauthorized);
        }

        var user = await userManager.FindByIdAsync(userId.Value.ToString());

        if (user is null)
        {
            return Result<UserOutput>.Failure(ErrorMessages.User.NotFound);
        }

        var normalizedPhone = PhoneNumberHelper.Normalize(input.PhoneNumber);

        if (normalizedPhone is not null && await IsPhoneNumberTakenAsync(normalizedPhone, excludeUserId: userId.Value))
        {
            return Result<UserOutput>.Failure(ErrorMessages.User.PhoneNumberTaken);
        }

        user.FirstName = input.FirstName;
        user.LastName = input.LastName;
        user.PhoneNumber = normalizedPhone;
        user.Bio = input.Bio;

        var result = await userManager.UpdateAsync(user);

        if (!result.Succeeded)
        {
            logger.LogWarning("UpdateAsync failed for user '{UserId}': {Errors}",
                userId.Value, string.Join(", ", result.Errors.Select(e => e.Code)));
            return Result<UserOutput>.Failure(ErrorMessages.User.UpdateFailed);
        }

        // Audit first (LogAsync never throws). The eviction does not observe the request's token either.
        await auditService.LogAsync(AuditActions.ProfileUpdate, userId: userId.Value, ct: CancellationToken.None);
        await InvalidateUserCacheAsync(userId.Value);

        var authority = await roleAuthorityResolver.ResolvePlatformAsync(user.Id, cancellationToken);
        var logins = await userManager.GetLoginsAsync(user);
        var hasPassword = await userManager.HasPasswordAsync(user);

        return Result<UserOutput>.Success(ToOutput(CachedUserAccount.From(user, logins, hasPassword), authority));
    }

    /// <inheritdoc />
    public async Task<Result<UserOutput>> UploadAvatarAsync(byte[] imageData, string fileName, CancellationToken ct)
    {
        var userId = userContext.UserId;

        if (!userId.HasValue)
        {
            return Result<UserOutput>.Failure(ErrorMessages.User.NotAuthenticated, ErrorType.Unauthorized);
        }

        var user = await userManager.FindByIdAsync(userId.Value.ToString());

        if (user is null)
        {
            return Result<UserOutput>.Failure(ErrorMessages.User.NotFound);
        }

        var processResult = imageProcessingService.ProcessAvatar(imageData, fileName);
        if (!processResult.IsSuccess)
        {
            return Result<UserOutput>.Failure(processResult.Error ?? ErrorMessages.Avatar.ProcessingFailed);
        }

        var processed = processResult.Value;
        var storageKey = $"avatars/{userId.Value}.webp";

        var uploadResult = await fileStorageService.UploadAsync(storageKey, processed.ImageData, processed.ContentType, ct);
        if (!uploadResult.IsSuccess)
        {
            return Result<UserOutput>.Failure(uploadResult.Error ?? ErrorMessages.Avatar.ProcessingFailed);
        }

        user.HasAvatar = true;
        var updateResult = await userManager.UpdateAsync(user);

        if (!updateResult.Succeeded)
        {
            logger.LogError("Failed to update HasAvatar flag for user {UserId}: {Errors}",
                userId.Value, string.Join(", ", updateResult.Errors.Select(e => e.Code)));
            return Result<UserOutput>.Failure(ErrorMessages.Avatar.ProcessingFailed);
        }

        await auditService.LogAsync(AuditActions.AvatarUpload, userId: userId.Value, ct: CancellationToken.None);
        await InvalidateUserCacheAsync(userId.Value);

        return await GetCurrentUserAsync(ct);
    }

    /// <inheritdoc />
    public async Task<Result<UserOutput>> RemoveAvatarAsync(CancellationToken ct)
    {
        var userId = userContext.UserId;

        if (!userId.HasValue)
        {
            return Result<UserOutput>.Failure(ErrorMessages.User.NotAuthenticated, ErrorType.Unauthorized);
        }

        var user = await userManager.FindByIdAsync(userId.Value.ToString());

        if (user is null)
        {
            return Result<UserOutput>.Failure(ErrorMessages.User.NotFound);
        }

        var storageKey = $"avatars/{userId.Value}.webp";
        var deleteResult = await fileStorageService.DeleteAsync(storageKey, ct);

        if (!deleteResult.IsSuccess)
        {
            logger.LogWarning("Failed to delete avatar from storage for user {UserId}: {Error}",
                userId.Value, deleteResult.Error);
        }

        user.HasAvatar = false;
        var updateResult = await userManager.UpdateAsync(user);

        if (!updateResult.Succeeded)
        {
            logger.LogError("Failed to clear HasAvatar flag for user {UserId}: {Errors}",
                userId.Value, string.Join(", ", updateResult.Errors.Select(e => e.Code)));
            return Result<UserOutput>.Failure(ErrorMessages.Avatar.ProcessingFailed);
        }

        await auditService.LogAsync(AuditActions.AvatarRemove, userId: userId.Value, ct: CancellationToken.None);
        await InvalidateUserCacheAsync(userId.Value);

        return await GetCurrentUserAsync(ct);
    }

    /// <inheritdoc />
    public async Task<Result<FileDownloadOutput>> GetAvatarAsync(Guid userId, CancellationToken ct)
    {
        // A shared workspace or platform grant never conveys access to another account's files.
        if (userId == Guid.Empty || userContext.UserId != userId)
        {
            return Result<FileDownloadOutput>.Failure(ErrorMessages.Avatar.NotFound, ErrorType.NotFound);
        }

        var user = await userManager.FindByIdAsync(userId.ToString());

        if (user is null || !user.HasAvatar)
        {
            return Result<FileDownloadOutput>.Failure(ErrorMessages.Avatar.NotFound, ErrorType.NotFound);
        }

        var storageKey = $"avatars/{userId}.webp";
        return await fileStorageService.DownloadAsync(storageKey, ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Counts <see cref="UserSession"/> records of the caller that no account-wide revocation marked and that still
    /// hold at least one unused, unrevoked refresh token matching the record's user, persistence and absolute expiry.
    /// A family without a session record is not counted. The expiry must reach the next whole UTC second, because
    /// <see cref="Features.Authentication.Services.AccessTokenWindow.TryCreate"/> rejects a refresh before that.
    /// </remarks>
    public async Task<Result<int>> GetActiveSessionCountAsync(CancellationToken cancellationToken = default)
    {
        var userId = userContext.UserId;

        if (!userId.HasValue)
        {
            return Result<int>.Failure(ErrorMessages.User.NotAuthenticated, ErrorType.Unauthorized);
        }

        var callerId = userId.Value;
        var utcNow = timeProvider.GetUtcNow().UtcDateTime;
        var refreshableUntil = utcNow.AddTicks(-(utcNow.Ticks % TimeSpan.TicksPerSecond)).AddSeconds(1);
        var count = await dbContext.Set<UserSession>()
            .Where(s => s.UserId == callerId && s.Id != Guid.Empty && s.RevokedAt == null
                        && s.ExpiresAt >= refreshableUntil
                        && dbContext.RefreshTokens.Any(t => t.SessionId == s.Id && t.UserId == callerId
                                                            && !t.IsUsed && !t.IsInvalidated
                                                            && t.IsPersistent == s.IsPersistent
                                                            && t.ExpiredAt == s.ExpiresAt))
            .CountAsync(cancellationToken);

        return Result<int>.Success(count);
    }

    /// <inheritdoc />
    public async Task<Result> DeleteAccountAsync(DeleteAccountInput input, CancellationToken cancellationToken = default)
    {
        var userId = userContext.UserId;

        if (!userId.HasValue)
        {
            return Result.Failure(ErrorMessages.User.NotAuthenticated, ErrorType.Unauthorized);
        }

        var user = await userManager.FindByIdAsync(userId.Value.ToString());

        if (user is null)
        {
            return Result.Failure(ErrorMessages.User.NotFound);
        }

        var hadAvatar = false;
        var deletion = new AccountDeletion(dbContext, userManager, platformOperatorGuard, timeProvider, logger);
        var deletionResult = await deletion.ExecuteAsync(user, userId.Value, async target =>
        {
            hadAvatar = target.HasAvatar;
            return await userManager.CheckPasswordAsync(target, input.Password)
                ? Result.Success()
                : Result.Failure(ErrorMessages.User.DeleteInvalidPassword);
        }, cancellationToken);
        if (deletionResult.IsFailure)
        {
            return deletionResult;
        }

        ClearAuthCookies();

        // Committed deletion removes refresh tokens and makes the account lookup fail.
        // Invalidate the legacy stamp key for deployments with a shared cache during upgrade.
        await hybridCache.RemoveAsync(CacheKeys.SecurityStamp(userId.Value), CancellationToken.None);

        // Clean up avatar from storage if present (best-effort, never blocks the response)
        if (hadAvatar)
        {
            var avatarDeleteResult = await fileStorageService.DeleteAsync($"avatars/{userId.Value}.webp", CancellationToken.None);
            if (!avatarDeleteResult.IsSuccess)
            {
                logger.LogWarning("Failed to delete avatar for user {UserId} during account deletion: {Error}",
                    userId.Value, avatarDeleteResult.Error);
            }
        }

        await InvalidateUserCacheAsync(userId.Value);

        return Result.Success();
    }

    private void ClearAuthCookies()
    {
        cookieService.DeleteCookie(CookieNames.AccessToken);
        cookieService.DeleteCookie(CookieNames.RefreshToken);
    }

    private async Task InvalidateUserCacheAsync(Guid userId)
    {
        var cacheKey = CacheKeys.User(userId);
        await hybridCache.RemoveAsync(cacheKey);
    }

    /// <summary>
    /// Combines stable account data with the platform authority resolved for the current call.
    /// </summary>
    private static UserOutput ToOutput(CachedUserAccount account, UserAuthority authority) =>
        new(
            Id: account.Id,
            UserName: account.UserName,
            FirstName: account.FirstName,
            LastName: account.LastName,
            PhoneNumber: account.PhoneNumber,
            Bio: account.Bio,
            HasAvatar: account.HasAvatar,
            Roles: authority.RoleNames,
            Permissions: ToPublicPermissions(authority.Permissions),
            IsEmailConfirmed: account.IsEmailConfirmed,
            IsTwoFactorEnabled: account.IsTwoFactorEnabled,
            LinkedProviders: account.LinkedProviders,
            HasPassword: account.HasPassword);

    /// <summary>
    /// Converts platform authority into the list exposed to API consumers: only defined platform-scope
    /// permissions, by name, in catalogue order. The platform resolver already expands an operator role by
    /// name, so nothing is expanded here; a wildcard, a tenant-scope permission or an unknown value fails
    /// closed and is never exposed.
    /// </summary>
    private static IReadOnlyList<string> ToPublicPermissions(IReadOnlySet<string> permissions) =>
        AppPermissions.Platform.Where(permissions.Contains).ToList();

    /// <summary>
    /// Checks whether any existing user already has the given normalized phone number.
    /// </summary>
    private async Task<bool> IsPhoneNumberTakenAsync(string normalizedPhone, Guid excludeUserId)
    {
        return await userManager.Users
            .AnyAsync(u =>
                u.PhoneNumber != null
                && u.PhoneNumber == normalizedPhone
                && u.Id != excludeUserId);
    }

    /// <summary>
    /// The account data cached under <see cref="CacheKeys.User"/>: everything the current user
    /// endpoint returns except roles and permissions, which are never cached: the cache may be shared
    /// across replicas and is evicted best-effort. Serialized by <see cref="HybridCache"/>, so it holds
    /// only plain values, and any extra member in a stored entry is ignored on read.
    /// </summary>
    /// <param name="Id">The user's unique identifier.</param>
    /// <param name="UserName">The user's username (same as email in this system).</param>
    /// <param name="FirstName">The user's first name, or <c>null</c> if not set.</param>
    /// <param name="LastName">The user's last name, or <c>null</c> if not set.</param>
    /// <param name="PhoneNumber">The user's phone number, or <c>null</c> if not set.</param>
    /// <param name="Bio">The user's biography text, or <c>null</c> if not set.</param>
    /// <param name="HasAvatar">Whether the user has an uploaded avatar image.</param>
    /// <param name="IsEmailConfirmed">Whether the user's email address has been confirmed.</param>
    /// <param name="IsTwoFactorEnabled">Whether the user has two-factor authentication enabled.</param>
    /// <param name="LinkedProviders">External OAuth2 providers linked to this account.</param>
    /// <param name="HasPassword">Whether the user has a password set.</param>
    private sealed record CachedUserAccount(
        Guid Id,
        string UserName,
        string? FirstName,
        string? LastName,
        string? PhoneNumber,
        string? Bio,
        bool HasAvatar,
        bool IsEmailConfirmed,
        bool IsTwoFactorEnabled,
        string[] LinkedProviders,
        bool HasPassword)
    {
        /// <summary>
        /// Captures the account data of <paramref name="user"/>.
        /// </summary>
        public static CachedUserAccount From(ApplicationUser user, IList<UserLoginInfo> logins, bool hasPassword) =>
            new(
                Id: user.Id,
                UserName: user.UserName!,
                FirstName: user.FirstName,
                LastName: user.LastName,
                PhoneNumber: user.PhoneNumber,
                Bio: user.Bio,
                HasAvatar: user.HasAvatar,
                IsEmailConfirmed: user.EmailConfirmed,
                IsTwoFactorEnabled: user.TwoFactorEnabled,
                LinkedProviders: logins.Select(l => l.LoginProvider).ToArray(),
                HasPassword: hasPassword);
    }
}
