using System.Data;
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
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// Identity-backed implementation of <see cref="IUserService"/> with HybridCache caching.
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
    ITenantContext tenantContext,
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

        var cacheKey = CacheKeys.User(userId.Value);

        var output = await hybridCache.GetOrCreateAsync<UserOutput?>(
            cacheKey,
            async ct =>
            {
                var user = await userManager.FindByIdAsync(userId.Value.ToString());

                if (user is null)
                {
                    return null;
                }

                var authority = await roleAuthorityResolver.ResolveAsync(user.Id, tenantContext.Current, ct);
                var logins = await userManager.GetLoginsAsync(user);
                var hasPassword = await userManager.HasPasswordAsync(user);

                return new UserOutput(
                    Id: user.Id,
                    UserName: user.UserName!,
                    FirstName: user.FirstName,
                    LastName: user.LastName,
                    PhoneNumber: user.PhoneNumber,
                    Bio: user.Bio,
                    HasAvatar: user.HasAvatar,
                    Roles: authority.RoleNames,
                    Permissions: ToPublicPermissions(authority.Permissions),
                    IsEmailConfirmed: user.EmailConfirmed,
                    IsTwoFactorEnabled: user.TwoFactorEnabled,
                    LinkedProviders: logins.Select(l => l.LoginProvider).ToList(),
                    HasPassword: hasPassword);
            },
            UserCacheOptions,
            cancellationToken: cancellationToken);

        return output is not null
            ? Result<UserOutput>.Success(output)
            : Result<UserOutput>.Failure(ErrorMessages.User.NotFound);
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

        var authority = await roleAuthorityResolver.ResolveAsync(user.Id, tenantContext.Current, cancellationToken);
        var logins = await userManager.GetLoginsAsync(user);
        var hasPassword = await userManager.HasPasswordAsync(user);

        var output = new UserOutput(
            Id: user.Id,
            UserName: user.UserName!,
            FirstName: user.FirstName,
            LastName: user.LastName,
            PhoneNumber: user.PhoneNumber,
            Bio: user.Bio,
            HasAvatar: user.HasAvatar,
            Roles: authority.RoleNames,
            Permissions: ToPublicPermissions(authority.Permissions),
            IsEmailConfirmed: user.EmailConfirmed,
            IsTwoFactorEnabled: user.TwoFactorEnabled,
            LinkedProviders: logins.Select(l => l.LoginProvider).ToList(),
            HasPassword: hasPassword);

        return Result<UserOutput>.Success(output);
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
    /// Siblings share the session ID and absolute expiry. Before session IDs were recorded, expiry and
    /// persistence were the only shared identifiers. Legacy sign-ins expiring in the same microsecond
    /// with the same persistence count once until those sessions expire.
    /// </remarks>
    public async Task<Result<int>> GetActiveSessionCountAsync(CancellationToken cancellationToken = default)
    {
        var userId = userContext.UserId;

        if (!userId.HasValue)
        {
            return Result<int>.Failure(ErrorMessages.User.NotAuthenticated, ErrorType.Unauthorized);
        }

        // Usable exactly when TokenSessionService.RefreshTokenAsync would rotate it
        var utcNow = timeProvider.GetUtcNow().UtcDateTime;
        var count = await dbContext.RefreshTokens
            .Where(t => t.UserId == userId.Value && !t.IsUsed && !t.IsInvalidated && t.ExpiredAt >= utcNow)
            .Select(t => new { t.SessionId, t.ExpiredAt, t.IsPersistent })
            .Distinct()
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

        var passwordValid = await userManager.CheckPasswordAsync(user, input.Password);

        if (!passwordValid)
        {
            return Result.Failure(ErrorMessages.User.DeleteInvalidPassword);
        }

        // Captured before the mutation: the entity is detached after a committed delete.
        var hadAvatar = user.HasAvatar;

        // Lockout invariant: self-deletion may not leave zero platform operators. The capture
        // is taken inside the transaction but before the mutation, so the re-check still
        // fires after the user's role assignments are gone.
        //
        // Capture, mutation and re-check share one transaction so two concurrent
        // self-deletions of the last two platform operators cannot jointly leave zero
        // holders, and a user who becomes an operator concurrently cannot slip past a stale
        // capture. Serializable is required: at READ COMMITTED a reader neither blocks on nor
        // sees a concurrent uncommitted delete of a different row, so both re-checks could
        // still pass. Under serializable isolation Postgres aborts one transaction with a
        // serialization failure, which Npgsql marks transient; the retrying execution
        // strategy re-runs the delegate and the fresh capture then fails with the stable
        // error code. The InMemory test provider is not relational and ignores
        // transactions, hence the provider guard.
        var deletionResult = Result.Success();
        var isRetry = false;
        var commitAttempted = false;
        var strategy = dbContext.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            if (isRetry)
            {
                // A failed attempt leaves the change tracker dirty (Identity rotated the
                // tracked user's ConcurrencyStamp and staged row changes that were rolled
                // back), so retry from a clean tracker and a freshly loaded user.
                dbContext.ChangeTracker.Clear();
                var reloaded = await userManager.FindByIdAsync(userId.Value.ToString());
                if (reloaded is null)
                {
                    // A lost commit acknowledgement can trigger a retry after the delete was saved
                    if (commitAttempted)
                    {
                        return;
                    }

                    deletionResult = Result.Failure(ErrorMessages.User.NotFound);
                    return;
                }

                user = reloaded;
            }

            isRetry = true;

            await using var transaction = dbContext.Database.IsRelational()
                ? await dbContext.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                : await dbContext.Database.BeginTransactionAsync(cancellationToken);

            var operatorCapture = await platformOperatorGuard.CaptureForUserDeletionAsync(userId.Value,
                ErrorMessages.User.LastPlatformOperatorCannotDelete, cancellationToken);
            if (operatorCapture.IsFailure)
            {
                deletionResult = operatorCapture;
                return;
            }

            var result = await userManager.DeleteAsync(user);
            if (!result.Succeeded)
            {
                logger.LogWarning("DeleteAsync failed for user '{UserId}': {Errors}",
                    userId.Value, string.Join(", ", result.Errors.Select(e => e.Code)));
                deletionResult = Result.Failure(ErrorMessages.User.DeleteFailed);
                return;
            }

            deletionResult = await platformOperatorGuard.RecheckAsync(operatorCapture.Value, cancellationToken);
            if (deletionResult.IsFailure)
            {
                return;
            }

            commitAttempted = true;
            // Not cancellable: a commit cancelled by a client disconnect can still be saved, which would
            // skip the audit event and everything after it
            await transaction.CommitAsync(CancellationToken.None);
        });

        if (deletionResult.IsFailure)
        {
            return deletionResult;
        }

        // Side effects run only after a committed delete: on rollback the surviving user
        // must keep sessions and avatar, and no audit record may claim a deletion that
        // never happened. Audit first (LogAsync never throws). Nothing below observes the request's token.
        await auditService.LogAsync(AuditActions.AccountDeletion, userId: userId.Value, ct: CancellationToken.None);
        ClearAuthCookies();

        // Refresh tokens cascade-delete with the user row, and stamp validation fails
        // closed for a missing user, so evicting the cached security stamp is all that is
        // needed to kill in-flight access tokens. Rotating the stamp via UserManager would
        // issue an update against the deleted row and poison the change tracker.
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
    /// Converts an effective permission set into the list exposed to API consumers. A set
    /// holding the wildcard expands to the full permission catalogue so consumers can keep
    /// doing exact membership checks; the wildcard itself is never exposed.
    /// </summary>
    private static IReadOnlyList<string> ToPublicPermissions(IReadOnlySet<string> permissions) =>
        permissions.Contains(AppPermissions.Wildcard)
            ? AppPermissions.All
            : permissions.ToList();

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
}
