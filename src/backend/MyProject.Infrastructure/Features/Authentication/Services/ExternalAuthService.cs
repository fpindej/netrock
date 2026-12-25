using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyProject.Application.Caching.Constants;
using MyProject.Application.Cookies;
using MyProject.Application.Cookies.Constants;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Authentication;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services.ExternalProviders;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Authentication.Services;

/// <summary>
/// Implementation of <see cref="IExternalAuthService"/> handling OAuth2 authorization flows,
/// account linking, and provider management.
/// </summary>
internal class ExternalAuthService(
    UserManager<ApplicationUser> userManager,
    TimeProvider timeProvider,
    IUserContext userContext,
    IAuditService auditService,
    HybridCache hybridCache,
    ITokenSessionService tokenSessionService,
    ICookieService cookieService,
    IOptions<ExternalAuthOptions> externalAuthOptions,
    IEnumerable<IExternalAuthProvider> providers,
    IProviderConfigService providerConfigService,
    ILogger<ExternalAuthService> logger,
    MyProjectDbContext dbContext) : IExternalAuthService
{
    private readonly ExternalAuthOptions _externalOptions = externalAuthOptions.Value;

    /// <inheritdoc />
    public async Task<Result<ExternalChallengeOutput>> CreateChallengeAsync(
        ExternalChallengeInput input, bool useCookies, CancellationToken cancellationToken)
    {
        if (!_externalOptions.AllowedRedirectUris.Contains(input.RedirectUri, StringComparer.OrdinalIgnoreCase))
        {
            return Result<ExternalChallengeOutput>.Failure(
                ErrorMessages.ExternalAuth.InvalidRedirectUri, ErrorType.Validation);
        }

        var provider = providers.FirstOrDefault(p =>
            string.Equals(p.Name, input.Provider, StringComparison.OrdinalIgnoreCase));

        if (provider is null)
        {
            return Result<ExternalChallengeOutput>.Failure(
                ErrorMessages.ExternalAuth.ProviderNotConfigured, ErrorType.Validation);
        }

        var credentialsOutput = await providerConfigService.GetCredentialsAsync(provider.Name, cancellationToken);
        if (credentialsOutput is null)
        {
            return Result<ExternalChallengeOutput>.Failure(
                ErrorMessages.ExternalAuth.ProviderNotConfigured, ErrorType.Validation);
        }

        var credentials = new ProviderCredentials(credentialsOutput.ClientId, credentialsOutput.ClientSecret);
        var stateToken = GenerateStateToken();
        var utcNow = timeProvider.GetUtcNow().UtcDateTime;

        var stateEntity = new ExternalAuthState
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256(stateToken),
            Provider = provider.Name,
            RedirectUri = input.RedirectUri,
            UserId = userContext.UserId,
            CreatedAt = utcNow,
            ExpiresAt = utcNow.Add(_externalOptions.StateLifetime),
            IsUsed = false
        };

        dbContext.ExternalAuthStates.Add(stateEntity);
        await dbContext.SaveChangesAsync(cancellationToken);

        if (useCookies)
        {
            // No expiry on the cookie: the server enforces the state lifetime and reports StateExpired
            cookieService.SetSecureCookie(CookieNames.ExternalAuthState, stateEntity.Token);
        }

        var authorizationUrl = provider.BuildAuthorizationUrl(credentials, stateToken, input.RedirectUri);

        return Result<ExternalChallengeOutput>.Success(new ExternalChallengeOutput(authorizationUrl));
    }

    /// <inheritdoc />
    public async Task<Result<ExternalCallbackOutput>> HandleCallbackAsync(
        ExternalCallbackInput input, bool useCookies, CancellationToken cancellationToken)
    {
        // 1. Validate state token. A foreign callback link fails here without touching the
        // browser's own pending flow, so neither the state nor the cookie is consumed.
        if (useCookies && !TryConsumeStateCookie(input.State))
        {
            return Result<ExternalCallbackOutput>.Failure(
                ErrorMessages.ExternalAuth.InvalidState, ErrorType.Validation);
        }

        var stateResult = await ResolveStateAsync(input.State, cancellationToken);
        if (!stateResult.IsSuccess)
        {
            return Result<ExternalCallbackOutput>.Failure(
                stateResult.Error ?? ErrorMessages.ExternalAuth.InvalidState,
                stateResult.ErrorType ?? ErrorType.Validation);
        }

        var state = stateResult.Value;

        // The caller must be exactly who created the state (both null = sign-in). The state cookie alone
        // is not enough to link: it would let a signed-out browser complete the link. The state is bound to
        // the user, not the session, so the same user can still complete it after signing in again.
        if (userContext.UserId != state.UserId)
        {
            logger.LogWarning(
                "External auth callback rejected: caller '{CallerUserId}' does not match state user '{StateUserId}'",
                userContext.UserId, state.UserId);
            return Result<ExternalCallbackOutput>.Failure(
                ErrorMessages.ExternalAuth.InvalidState, ErrorType.Validation);
        }

        var provider = providers.FirstOrDefault(p =>
            string.Equals(p.Name, state.Provider, StringComparison.OrdinalIgnoreCase));

        if (provider is null)
        {
            return Result<ExternalCallbackOutput>.Failure(
                ErrorMessages.ExternalAuth.ProviderNotConfigured, ErrorType.Validation);
        }

        // 2. Exchange code for user info
        var credentialsOutput = await providerConfigService.GetCredentialsAsync(provider.Name, cancellationToken);
        if (credentialsOutput is null)
        {
            return Result<ExternalCallbackOutput>.Failure(
                ErrorMessages.ExternalAuth.ProviderNotConfigured, ErrorType.Validation);
        }

        var credentials = new ProviderCredentials(credentialsOutput.ClientId, credentialsOutput.ClientSecret);
        ExternalUserInfo externalUser;
        try
        {
            externalUser = await provider.ExchangeCodeAsync(credentials, input.Code, state.RedirectUri, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Code exchange failed for provider {Provider}", state.Provider);
            return Result<ExternalCallbackOutput>.Failure(
                ErrorMessages.ExternalAuth.CodeExchangeFailed, ErrorType.Validation);
        }

        // 3. Check for existing link
        var existingLogin = await FindExistingLoginAsync(state.Provider, externalUser.ProviderKey, cancellationToken);

        if (existingLogin is not null)
        {
            return await HandleExistingLinkAsync(
                existingLogin, state.UserId, state.Provider, useCookies, cancellationToken);
        }

        // 4. No existing link
        if (state.UserId.HasValue)
        {
            return await LinkToAuthenticatedUserAsync(
                state.UserId.Value, state.Provider, externalUser, useCookies, cancellationToken);
        }

        return await HandleUnauthenticatedAsync(
            state.Provider, externalUser, useCookies, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Result> UnlinkProviderAsync(string provider, CancellationToken cancellationToken)
    {
        var userId = userContext.UserId;
        if (!userId.HasValue)
        {
            return Result.Failure(ErrorMessages.Auth.NotAuthenticated, ErrorType.Unauthorized);
        }

        var user = await userManager.FindByIdAsync(userId.Value.ToString());
        if (user is null)
        {
            return Result.Failure(ErrorMessages.Auth.UserNotFound, ErrorType.Unauthorized);
        }

        var logins = await userManager.GetLoginsAsync(user);
        var login = logins.FirstOrDefault(l =>
            string.Equals(l.LoginProvider, provider, StringComparison.OrdinalIgnoreCase));

        if (login is null)
        {
            return Result.Failure(ErrorMessages.ExternalAuth.ProviderNotLinked, ErrorType.Validation);
        }

        var hasPassword = await userManager.HasPasswordAsync(user);
        if (!hasPassword && logins.Count <= 1)
        {
            return Result.Failure(ErrorMessages.ExternalAuth.CannotUnlinkLastMethod, ErrorType.Validation);
        }

        var result = await userManager.RemoveLoginAsync(user, login.LoginProvider, login.ProviderKey);
        if (!result.Succeeded)
        {
            return Result.Failure(ErrorMessages.ExternalAuth.ProviderError);
        }

        await hybridCache.RemoveAsync(CacheKeys.User(userId.Value), cancellationToken);

        await auditService.LogAsync(AuditActions.ExternalAccountUnlinked, userId: userId.Value,
            metadata: JsonSerializer.Serialize(new { provider }), ct: cancellationToken);

        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ExternalProviderInfo>> GetAvailableProvidersAsync(
        CancellationToken cancellationToken)
    {
        var configs = await providerConfigService.GetAllAsync(cancellationToken);
        return configs
            .Where(c => c.IsEnabled)
            .Select(c => new ExternalProviderInfo(c.Provider, c.DisplayName))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetLinkedProvidersAsync(Guid userId, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return [];
        }

        var logins = await userManager.GetLoginsAsync(user);
        return logins.Select(l => l.LoginProvider).ToList();
    }

    /// <inheritdoc />
    public async Task<Result> SetPasswordAsync(SetPasswordInput input, CancellationToken cancellationToken)
    {
        var userId = userContext.UserId;
        if (!userId.HasValue)
        {
            return Result.Failure(ErrorMessages.Auth.NotAuthenticated, ErrorType.Unauthorized);
        }

        var user = await userManager.FindByIdAsync(userId.Value.ToString());
        if (user is null)
        {
            return Result.Failure(ErrorMessages.Auth.UserNotFound, ErrorType.Unauthorized);
        }

        if (await userManager.HasPasswordAsync(user))
        {
            return Result.Failure(ErrorMessages.ExternalAuth.PasswordAlreadySet, ErrorType.Validation);
        }

        var result = await userManager.AddPasswordAsync(user, input.NewPassword);
        if (!result.Succeeded)
        {
            logger.LogError("Failed to set password for user {UserId}: {ErrorCodes}",
                userId.Value, string.Join(", ", result.Errors.Select(e => e.Code)));
            return Result.Failure(ErrorMessages.ExternalAuth.PasswordSetFailed);
        }

        await hybridCache.RemoveAsync(CacheKeys.User(userId.Value), cancellationToken);

        await auditService.LogAsync(AuditActions.PasswordSet, userId: userId.Value, ct: cancellationToken);

        return Result.Success();
    }

    /// <summary>
    /// Checks that the state cookie belongs to the given state token and deletes it on a match.
    /// </summary>
    private bool TryConsumeStateCookie(string plainToken)
    {
        var cookie = cookieService.GetCookie(CookieNames.ExternalAuthState);
        if (cookie is null || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(cookie), Encoding.UTF8.GetBytes(HashHelper.Sha256(plainToken))))
        {
            return false;
        }

        cookieService.DeleteCookie(CookieNames.ExternalAuthState);
        return true;
    }

    private async Task<Result<ExternalAuthState>> ResolveStateAsync(
        string plainToken, CancellationToken cancellationToken)
    {
        var hashedToken = HashHelper.Sha256(plainToken);
        var utcNow = timeProvider.GetUtcNow().UtcDateTime;

        // Load only if the token is valid, unused, and not expired. A concurrent callback can still
        // load the same unused row; the claim below decides which one wins.
        var state = await dbContext.ExternalAuthStates
            .FirstOrDefaultAsync(s => s.Token == hashedToken && !s.IsUsed && s.ExpiresAt >= utcNow,
                cancellationToken);

        if (state is null)
        {
            // Distinguish expired from invalid/already-used for a better error message.
            // Note: a used token that also happens to be expired will report "expired" rather
            // than "invalid". This is acceptable since both cases deny the request.
            var isExpired = await dbContext.ExternalAuthStates
                .AnyAsync(s => s.Token == hashedToken && s.ExpiresAt < utcNow, cancellationToken);

            return isExpired
                ? Result<ExternalAuthState>.Failure(
                    ErrorMessages.ExternalAuth.StateExpired, ErrorType.Validation)
                : Result<ExternalAuthState>.Failure(
                    ErrorMessages.ExternalAuth.InvalidState, ErrorType.Validation);
        }

        // Atomic single-use claim: IsUsed is a concurrency token, so exactly one callback wins the transition.
        state.IsUsed = true;
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex) when (ex.Entries.Any(e => ReferenceEquals(e.Entity, state)))
        {
            // Another callback claimed the state (or it was deleted) first. Detach the losing claim so a
            // later save in this scope does not send it again.
            dbContext.Entry(state).State = EntityState.Detached;
            logger.LogWarning("External auth callback rejected: state {StateId} was consumed concurrently", state.Id);
            return Result<ExternalAuthState>.Failure(
                ErrorMessages.ExternalAuth.InvalidState, ErrorType.Validation);
        }

        return Result<ExternalAuthState>.Success(state);
    }

    private async Task<ApplicationUser?> FindExistingLoginAsync(
        string provider, string providerKey, CancellationToken cancellationToken)
    {
        var login = await dbContext.Set<IdentityUserLogin<Guid>>()
            .FirstOrDefaultAsync(l => l.LoginProvider == provider && l.ProviderKey == providerKey,
                cancellationToken);

        if (login is null)
        {
            return null;
        }

        return await userManager.FindByIdAsync(login.UserId.ToString());
    }

    private async Task<Result<ExternalCallbackOutput>> HandleExistingLinkAsync(
        ApplicationUser linkedUser, Guid? authenticatedUserId, string provider,
        bool useCookies, CancellationToken cancellationToken)
    {
        if (!authenticatedUserId.HasValue)
        {
            // Check lockout before issuing tokens
            if (await userManager.IsLockedOutAsync(linkedUser))
            {
                await auditService.LogAsync(AuditActions.ExternalLoginFailure, userId: linkedUser.Id,
                    metadata: JsonSerializer.Serialize(new { provider, reason = "account_locked" }),
                    ct: cancellationToken);

                return Result<ExternalCallbackOutput>.Failure(
                    ErrorMessages.Auth.LoginAccountLocked, ErrorType.Unauthorized);
            }

            // Not logged in, existing link -> login
            var tokens = await tokenSessionService.GenerateTokensAsync(linkedUser, useCookies, rememberMe: false, cancellationToken);
            await auditService.LogAsync(AuditActions.ExternalLoginSuccess, userId: linkedUser.Id,
                metadata: JsonSerializer.Serialize(new { provider }), ct: cancellationToken);

            return Result<ExternalCallbackOutput>.Success(
                new ExternalCallbackOutput(tokens, IsNewUser: false, Provider: provider, IsLinkOnly: false));
        }

        if (authenticatedUserId.Value == linkedUser.Id)
        {
            // Already linked to this user
            return Result<ExternalCallbackOutput>.Success(
                new ExternalCallbackOutput(Tokens: null, IsNewUser: false, Provider: provider, IsLinkOnly: true));
        }

        // Linked to a different user
        return Result<ExternalCallbackOutput>.Failure(
            ErrorMessages.ExternalAuth.AlreadyLinkedToOtherUser, ErrorType.Validation);
    }

    private async Task<Result<ExternalCallbackOutput>> LinkToAuthenticatedUserAsync(
        Guid userId, string provider, ExternalUserInfo externalUser,
        bool useCookies, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return Result<ExternalCallbackOutput>.Failure(
                ErrorMessages.Auth.UserNotFound, ErrorType.Unauthorized);
        }

        var addResult = await userManager.AddLoginAsync(user,
            new UserLoginInfo(provider, externalUser.ProviderKey, provider));

        if (!addResult.Succeeded)
        {
            return Result<ExternalCallbackOutput>.Failure(
                ErrorMessages.ExternalAuth.ProviderError, ErrorType.Validation);
        }

        await hybridCache.RemoveAsync(CacheKeys.User(userId), cancellationToken);

        await auditService.LogAsync(AuditActions.ExternalAccountLinked, userId: userId,
            metadata: JsonSerializer.Serialize(new { provider }), ct: cancellationToken);

        return Result<ExternalCallbackOutput>.Success(
            new ExternalCallbackOutput(Tokens: null, IsNewUser: false, Provider: provider, IsLinkOnly: true));
    }

    private async Task<Result<ExternalCallbackOutput>> HandleUnauthenticatedAsync(
        string provider, ExternalUserInfo externalUser,
        bool useCookies, CancellationToken cancellationToken)
    {
        // Rejected before the email lookup, so the answer is the same whether or not an account exists, and
        // an unverified email can never create (squat) an account. An already linked login never gets here:
        // it signs in by provider key in HandleExistingLinkAsync.
        if (!externalUser.EmailVerified)
        {
            await auditService.LogAsync(AuditActions.ExternalLoginFailure,
                metadata: JsonSerializer.Serialize(new { provider, reason = "provider_email_not_verified" }),
                ct: cancellationToken);

            return Result<ExternalCallbackOutput>.Failure(
                ErrorMessages.ExternalAuth.EmailNotVerified, ErrorType.Validation);
        }

        var existingUser = await userManager.FindByEmailAsync(externalUser.Email);

        if (existingUser is not null)
        {
            if (!existingUser.EmailConfirmed)
            {
                await auditService.LogAsync(AuditActions.ExternalLoginFailure, userId: existingUser.Id,
                    metadata: JsonSerializer.Serialize(new { provider, reason = "email_not_verified" }),
                    ct: cancellationToken);

                return Result<ExternalCallbackOutput>.Failure(
                    ErrorMessages.ExternalAuth.EmailNotVerified, ErrorType.Validation);
            }

            if (await userManager.IsLockedOutAsync(existingUser))
            {
                await auditService.LogAsync(AuditActions.ExternalLoginFailure, userId: existingUser.Id,
                    metadata: JsonSerializer.Serialize(new { provider, reason = "account_locked" }),
                    ct: cancellationToken);

                return Result<ExternalCallbackOutput>.Failure(
                    ErrorMessages.Auth.LoginAccountLocked, ErrorType.Unauthorized);
            }

            // Auto-link by verified email
            var addResult = await userManager.AddLoginAsync(existingUser,
                new UserLoginInfo(provider, externalUser.ProviderKey, provider));

            if (!addResult.Succeeded)
            {
                return Result<ExternalCallbackOutput>.Failure(
                    ErrorMessages.ExternalAuth.ProviderError, ErrorType.Validation);
            }

            await hybridCache.RemoveAsync(CacheKeys.User(existingUser.Id), cancellationToken);

            var tokens = await tokenSessionService.GenerateTokensAsync(existingUser, useCookies, rememberMe: false, cancellationToken);

            await auditService.LogAsync(AuditActions.ExternalAccountLinked, userId: existingUser.Id,
                metadata: JsonSerializer.Serialize(new { provider, autoLinked = true }), ct: cancellationToken);
            await auditService.LogAsync(AuditActions.ExternalLoginSuccess, userId: existingUser.Id,
                metadata: JsonSerializer.Serialize(new { provider }), ct: cancellationToken);

            return Result<ExternalCallbackOutput>.Success(
                new ExternalCallbackOutput(tokens, IsNewUser: false, Provider: provider, IsLinkOnly: false));
        }

        // Create new user
        return await CreateUserFromExternalAsync(provider, externalUser, useCookies, cancellationToken);
    }

    private async Task<Result<ExternalCallbackOutput>> CreateUserFromExternalAsync(
        string provider, ExternalUserInfo externalUser,
        bool useCookies, CancellationToken cancellationToken)
    {
        // Same transaction and retry shape as AuthenticationService.Register: user, external login and role commit
        // together or not at all, and each attempt starts from a clean change tracker and a new user.
        Guid? committingUserId = null;
        Result<ApplicationUser> creation;
        try
        {
            creation = await dbContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                dbContext.ChangeTracker.Clear();

                // A commit can succeed and still report a transient failure. User, login and role commit
                // together, so an existing row means the previous attempt is complete.
                if (committingUserId is { } previousUserId
                    && await userManager.FindByIdAsync(previousUserId.ToString()) is { } committedUser)
                {
                    return Result<ApplicationUser>.Success(committedUser);
                }

                var user = new ApplicationUser
                {
                    UserName = externalUser.Email,
                    Email = externalUser.Email,
                    // HandleUnauthenticatedAsync admits only a provider-verified email
                    EmailConfirmed = true,
                    FirstName = externalUser.FirstName,
                    LastName = externalUser.LastName
                };

                // Default isolation suffices; the InMemory test provider ignores the transaction
                await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

                var createResult = await userManager.CreateAsync(user);
                if (!createResult.Succeeded)
                {
                    logger.LogError("Failed to create user '{MaskedEmail}' from external provider {Provider}: {ErrorCodes}",
                        PiiMasker.MaskEmail(externalUser.Email), provider,
                        string.Join(", ", createResult.Errors.Select(e => e.Code)));
                    return Result<ApplicationUser>.Failure(ErrorMessages.ExternalAuth.ProviderError);
                }

                var loginResult = await userManager.AddLoginAsync(user,
                    new UserLoginInfo(provider, externalUser.ProviderKey, provider));
                if (!loginResult.Succeeded)
                {
                    logger.LogError("Failed to link provider {Provider} to a new user, rolling back: {ErrorCodes}",
                        provider, string.Join(", ", loginResult.Errors.Select(e => e.Code)));
                    return Result<ApplicationUser>.Failure(ErrorMessages.ExternalAuth.ProviderError);
                }

                var roleResult = await userManager.AddToRoleAsync(user, AppRoles.User);
                if (!roleResult.Succeeded)
                {
                    logger.LogError("Default role assignment failed for a new user from external provider {Provider}, rolling back: {ErrorCodes}",
                        provider, string.Join(", ", roleResult.Errors.Select(e => e.Code)));
                    return Result<ApplicationUser>.Failure(ErrorMessages.ExternalAuth.ProviderError);
                }

                committingUserId = user.Id;
                // Not cancellable: a cancellation during the commit could leave the account committed
                // without its audit entry
                await transaction.CommitAsync(CancellationToken.None);

                return Result<ApplicationUser>.Success(user);
            });
        }
        catch
        {
            // Nothing a rolled-back attempt tracked may reach a later save on the shared context
            dbContext.ChangeTracker.Clear();
            throw;
        }

        if (creation.IsFailure)
        {
            dbContext.ChangeTracker.Clear();
            return Result<ExternalCallbackOutput>.Failure(
                creation.Error ?? ErrorMessages.ExternalAuth.ProviderError,
                creation.ErrorType ?? ErrorType.Validation);
        }

        // Session tokens, cookies and the audit entry follow the commit, so a rolled-back or retried attempt
        // never signs anyone in. Not cancellable: the account is committed, so a client abort must not skip them
        var createdUser = creation.Value;

        var tokens = await tokenSessionService.GenerateTokensAsync(createdUser, useCookies, rememberMe: false, CancellationToken.None);

        await auditService.LogAsync(AuditActions.ExternalAccountCreated, userId: createdUser.Id,
            metadata: JsonSerializer.Serialize(new { provider }), ct: CancellationToken.None);

        return Result<ExternalCallbackOutput>.Success(
            new ExternalCallbackOutput(tokens, IsNewUser: true, Provider: provider, IsLinkOnly: false));
    }

    private static string GenerateStateToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes);
    }
}
