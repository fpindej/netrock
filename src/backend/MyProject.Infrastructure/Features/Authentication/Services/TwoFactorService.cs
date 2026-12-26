using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Authentication;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Application.Identity;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Authentication.Services;

/// <summary>
/// Identity-backed implementation of <see cref="ITwoFactorService"/> for TOTP two-factor authentication management.
/// </summary>
internal class TwoFactorService(
    UserManager<ApplicationUser> userManager,
    IUserContext userContext,
    IAuditService auditService,
    HybridCache hybridCache,
    IOptions<AuthenticationOptions> authenticationOptions,
    ILogger<TwoFactorService> logger) : ITwoFactorService
{
    private const int RecoveryCodeCount = 10;
    private readonly AuthenticationOptions.TwoFactorOptions _twoFactorOptions = authenticationOptions.Value.TwoFactor;

    /// <inheritdoc />
    public async Task<Result<TwoFactorSetupOutput>> SetupAsync(CancellationToken ct)
    {
        var user = await GetCurrentUserAsync();
        if (user is null)
        {
            return Result<TwoFactorSetupOutput>.Failure(ErrorMessages.Auth.UserNotFound, ErrorType.Unauthorized);
        }

        if (user.TwoFactorEnabled)
        {
            return Result<TwoFactorSetupOutput>.Failure(ErrorMessages.TwoFactor.AlreadyEnabled);
        }

        // Intentionally reset on every setup call - ensures each setup attempt uses a fresh key,
        // preventing partial-setup attacks where a previous key was exposed but not yet confirmed.
        // Identity rotates the security stamp with the key, so the cached one is evicted.
        await userManager.ResetAuthenticatorKeyAsync(user);
        await hybridCache.EvictUserAuthCachesAsync([user.Id]);
        var key = await userManager.GetAuthenticatorKeyAsync(user);

        if (string.IsNullOrEmpty(key))
        {
            logger.LogError("Failed to generate authenticator key for user {UserId}", user.Id);
            return Result<TwoFactorSetupOutput>.Failure(ErrorMessages.TwoFactor.SetupFailed);
        }

        var email = user.Email ?? user.UserName ?? "user";
        var uri = GenerateOtpAuthUri(_twoFactorOptions.Issuer, email, key);

        return Result<TwoFactorSetupOutput>.Success(new TwoFactorSetupOutput(key, uri));
    }

    /// <inheritdoc />
    public async Task<Result<TwoFactorVerifySetupOutput>> VerifySetupAsync(string code, CancellationToken ct)
    {
        var user = await GetCurrentUserAsync();
        if (user is null)
        {
            return Result<TwoFactorVerifySetupOutput>.Failure(ErrorMessages.Auth.UserNotFound, ErrorType.Unauthorized);
        }

        if (user.TwoFactorEnabled)
        {
            return Result<TwoFactorVerifySetupOutput>.Failure(ErrorMessages.TwoFactor.AlreadyEnabled);
        }

        var isValid = await userManager.VerifyTwoFactorTokenAsync(
            user, TokenOptions.DefaultAuthenticatorProvider, code);

        if (!isValid)
        {
            return Result<TwoFactorVerifySetupOutput>.Failure(ErrorMessages.TwoFactor.VerificationFailed);
        }

        // Codes first: if they cannot be saved, two-factor authentication stays off and the user can try again
        var codes = await userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount);
        if (codes is null)
        {
            logger.LogError("Failed to save recovery codes while enabling 2FA for user {UserId}", user.Id);
            return Result<TwoFactorVerifySetupOutput>.Failure(ErrorMessages.TwoFactor.SetupFailed);
        }

        var enableResult = await userManager.SetTwoFactorEnabledAsync(user, true);
        if (!enableResult.Succeeded)
        {
            logger.LogError("Failed to enable 2FA for user {UserId}: {Errors}",
                user.Id, string.Join(", ", enableResult.Errors.Select(e => e.Code)));
            return Result<TwoFactorVerifySetupOutput>.Failure(ErrorMessages.TwoFactor.SetupFailed);
        }

        await auditService.LogAsync(AuditActions.TwoFactorEnabled, userId: user.Id, ct: CancellationToken.None);

        // Identity rotated the security stamp: access tokens issued before must stop working at once
        await hybridCache.EvictUserAuthCachesAsync([user.Id]);

        return Result<TwoFactorVerifySetupOutput>.Success(
            new TwoFactorVerifySetupOutput(codes.ToList()));
    }

    /// <inheritdoc />
    public async Task<Result> DisableAsync(string password, CancellationToken ct)
    {
        var user = await GetCurrentUserAsync();
        if (user is null)
        {
            return Result.Failure(ErrorMessages.Auth.UserNotFound, ErrorType.Unauthorized);
        }

        if (!user.TwoFactorEnabled)
        {
            return Result.Failure(ErrorMessages.TwoFactor.NotEnabled);
        }

        if (!await userManager.CheckPasswordAsync(user, password))
        {
            return Result.Failure(ErrorMessages.Auth.PasswordIncorrect);
        }

        var disableResult = await userManager.SetTwoFactorEnabledAsync(user, false);
        if (!disableResult.Succeeded)
        {
            logger.LogError("Failed to disable 2FA for user {UserId}: {Errors}",
                user.Id, string.Join(", ", disableResult.Errors.Select(e => e.Code)));
            return Result.Failure(ErrorMessages.TwoFactor.DisableFailed);
        }

        // Audit first (LogAsync never throws): resetting the key can still fail
        await auditService.LogAsync(AuditActions.TwoFactorDisabled, userId: user.Id, ct: CancellationToken.None);

        try
        {
            await userManager.ResetAuthenticatorKeyAsync(user);
        }
        finally
        {
            // Identity rotated the security stamp: access tokens issued before must stop working at once
            await hybridCache.EvictUserAuthCachesAsync([user.Id]);
        }

        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result<TwoFactorVerifySetupOutput>> RegenerateRecoveryCodesAsync(string password, CancellationToken ct)
    {
        var user = await GetCurrentUserAsync();
        if (user is null)
        {
            return Result<TwoFactorVerifySetupOutput>.Failure(ErrorMessages.Auth.UserNotFound, ErrorType.Unauthorized);
        }

        if (!user.TwoFactorEnabled)
        {
            return Result<TwoFactorVerifySetupOutput>.Failure(ErrorMessages.TwoFactor.NotEnabled);
        }

        if (!await userManager.CheckPasswordAsync(user, password))
        {
            return Result<TwoFactorVerifySetupOutput>.Failure(ErrorMessages.Auth.PasswordIncorrect);
        }

        var codes = await userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount);
        if (codes is null)
        {
            logger.LogError("Failed to save new recovery codes for user {UserId}", user.Id);
            return Result<TwoFactorVerifySetupOutput>.Failure(ErrorMessages.TwoFactor.RecoveryCodesFailed);
        }

        await auditService.LogAsync(AuditActions.TwoFactorRecoveryCodesRegenerated, userId: user.Id, ct: CancellationToken.None);

        return Result<TwoFactorVerifySetupOutput>.Success(
            new TwoFactorVerifySetupOutput(codes.ToList()));
    }

    /// <summary>
    /// Gets the current authenticated user from Identity.
    /// </summary>
    private async Task<ApplicationUser?> GetCurrentUserAsync()
    {
        var userId = userContext.UserId;
        if (!userId.HasValue)
        {
            return null;
        }
        return await userManager.FindByIdAsync(userId.Value.ToString());
    }

    /// <summary>
    /// Generates an otpauth:// URI for QR code scanning by authenticator apps.
    /// </summary>
    private static string GenerateOtpAuthUri(string issuer, string email, string key)
    {
        return $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(email)}?secret={key}&issuer={Uri.EscapeDataString(issuer)}&digits=6";
    }
}
