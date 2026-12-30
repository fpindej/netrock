using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Authentication;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Application.Features.Email;
using MyProject.Application.Features.Email.Models;
using MyProject.Application.Identity;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Email.Options;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Infrastructure.Telemetry;
using MyProject.Shared;
using Npgsql;

namespace MyProject.Infrastructure.Features.Authentication.Services;

/// <summary>
/// Identity-backed implementation of <see cref="IAuthenticationService"/> with JWT token rotation.
/// </summary>
internal class AuthenticationService(
    UserManager<ApplicationUser> userManager,
    SignInManager<ApplicationUser> signInManager,
    TimeProvider timeProvider,
    IUserContext userContext,
    ITemplatedEmailSender templatedEmailSender,
    EmailTokenService emailTokenService,
    IAuditService auditService,
    ITokenSessionService tokenSessionService,
    IOptions<AuthenticationOptions> authenticationOptions,
    IOptions<EmailOptions> emailOptions,
    ILogger<AuthenticationService> logger,
    MyProjectDbContext dbContext,
    AuthenticationMetrics metrics) : IAuthenticationService
{
    private readonly AuthenticationOptions.TwoFactorOptions _twoFactorOptions = authenticationOptions.Value.TwoFactor;
    private readonly AuthenticationOptions.EmailTokenOptions _emailTokenOptions = authenticationOptions.Value.EmailToken;
    private readonly EmailOptions _emailOptions = emailOptions.Value;

    /// <summary>
    /// How often a wrong password or code is counted again after another save of the same user got in first. Each conflict
    /// means another save succeeded, and the lockout threshold ends a burst of wrong attempts well before this.
    /// </summary>
    private const int MaxCountAttempts = 20;

    /// <summary>
    /// Minimum duration of <see cref="ForgotPasswordAsync"/>. Comfortably above the token, audit and email enqueue
    /// writes an existing account needs, so response timing does not reveal whether the account exists.
    /// </summary>
    internal static readonly TimeSpan ForgotPasswordMinimumDuration = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Audit reason for a sign-in that was accepted but issued nothing, because the account changed meanwhile.
    /// </summary>
    internal const string AccountChangedReason = "account_changed";

    /// <summary>
    /// Hash of a random throwaway password, computed lazily on first use with the
    /// DI-configured password hasher so that a customized work factor is reflected.
    /// Verifying candidate passwords against it always fails but costs the same as
    /// a real password check.
    /// </summary>
    private static string? _dummyPasswordHash;

    /// <inheritdoc />
    public async Task<Result<LoginOutput>> Login(string username, string password, bool useCookies = false, bool rememberMe = false, CancellationToken cancellationToken = default)
    {
        // No audit event below takes the request's token: a client that disconnects early must not hide its attempts
        var user = await userManager.FindByNameAsync(username);

        if (user is null)
        {
            // Burn a password verification so response timing does not reveal whether the account exists
            BurnDummyPasswordVerification(password);

            metrics.LoginFailed(LoginFailureReason.UnknownUser);
            await auditService.LogAsync(AuditActions.LoginFailure,
                metadata: JsonSerializer.Serialize(new { attemptedEmail = PiiMasker.MaskEmail(username) }),
                ct: CancellationToken.None);
            return Result<LoginOutput>.Failure(ErrorMessages.Auth.LoginInvalidCredentials, ErrorType.Unauthorized);
        }

        if (string.IsNullOrEmpty(user.PasswordHash))
        {
            // External-only (passwordless) account: CheckPasswordSignInAsync would short-circuit
            // without hashing, so burn a dummy verification to keep timing indistinguishable
            // from a wrong-password attempt, then return the same generic failure.
            BurnDummyPasswordVerification(password);

            metrics.LoginFailed(LoginFailureReason.NoPassword);
            await auditService.LogAsync(AuditActions.LoginFailure, userId: user.Id, ct: CancellationToken.None);
            return Result<LoginOutput>.Failure(ErrorMessages.Auth.LoginInvalidCredentials, ErrorType.Unauthorized);
        }

        if (await dbContext.IsSignInBlockedAsync(userManager, user))
        {
            // A locked account (failed attempts or an admin lock) answers exactly like a wrong password, or
            // repeated guesses would prove that a password account exists. The real password is never checked,
            // so a correct guess learns nothing and the failed-access count does not grow; the dummy
            // verification keeps the timing of the wrong-password path. The owner was emailed when the lock began.
            BurnDummyPasswordVerification(password);

            metrics.LoginFailed(LoginFailureReason.AccountLocked);
            await auditService.LogAsync(AuditActions.LoginFailure, userId: user.Id,
                metadata: JsonSerializer.Serialize(new { reason = "account_locked" }), ct: CancellationToken.None);
            return Result<LoginOutput>.Failure(ErrorMessages.Auth.LoginInvalidCredentials, ErrorType.Unauthorized);
        }

        var signInResult = await signInManager.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);
        if (LostUserSaveToAnotherRequest(user))
        {
            signInResult = signInResult.Succeeded
                ? await RecheckAfterLostRehashAsync(user, password)
                : await RecoverUnsavedAttemptAsync(user);
        }

        if (signInResult.IsLockedOut)
        {
            // The account was not locked before this attempt, so this failure tripped the lockout:
            // the one transition that notifies the owner, never each later attempt
            metrics.LoginFailed(LoginFailureReason.WrongPassword);
            metrics.LockoutTriggered(LockoutMethod.Password);
            await auditService.LogAsync(AuditActions.LoginFailure, userId: user.Id,
                metadata: JsonSerializer.Serialize(new { reason = "lockout_triggered" }), ct: CancellationToken.None);

            // Not cancellable: the lockout is committed, so a client abort must not suppress the owner's notice
            await SendAccountLockedEmailAsync(user, CancellationToken.None);

            return Result<LoginOutput>.Failure(ErrorMessages.Auth.LoginInvalidCredentials, ErrorType.Unauthorized);
        }

        if (!signInResult.Succeeded)
        {
            metrics.LoginFailed(LoginFailureReason.WrongPassword);
            await auditService.LogAsync(AuditActions.LoginFailure, userId: user.Id, ct: CancellationToken.None);
            return Result<LoginOutput>.Failure(ErrorMessages.Auth.LoginInvalidCredentials, ErrorType.Unauthorized);
        }

        // The password check just succeeded: the time this sign-in last verified the user's credentials
        var passwordVerifiedAt = timeProvider.GetUtcNow();

        if (user.TwoFactorEnabled)
        {
            var challengeToken = GenerateChallengeToken();
            var utcNow = timeProvider.GetUtcNow().UtcDateTime;

            var challenge = new TwoFactorChallenge
            {
                Id = Guid.NewGuid(),
                Token = HashHelper.Sha256(challengeToken),
                UserId = user.Id,
                CreatedAt = utcNow,
                ExpiresAt = utcNow.Add(_twoFactorOptions.ChallengeLifetime),
                IsUsed = false,
                IsRememberMe = rememberMe
            };

            if (!await dbContext.TrySaveIssuedAsync(user, challenge, timeProvider.GetUtcNow()))
            {
                return await RejectChangedAccountAsync();
            }

            return Result<LoginOutput>.Success(new LoginOutput(
                Tokens: null,
                ChallengeToken: challengeToken,
                RequiresTwoFactor: true));
        }

        var tokens = await tokenSessionService.GenerateTokensAsync(user, useCookies, rememberMe, passwordVerifiedAt);
        if (tokens is null)
        {
            return await RejectChangedAccountAsync();
        }

        await auditService.LogAsync(AuditActions.LoginSuccess, userId: user.Id, ct: CancellationToken.None);

        return Result<LoginOutput>.Success(new LoginOutput(
            Tokens: tokens,
            ChallengeToken: null,
            RequiresTwoFactor: false));

        // The password was correct when it was checked, but the account changed since then. The answer is the one a
        // retry with an old password gets.
        async Task<Result<LoginOutput>> RejectChangedAccountAsync()
        {
            metrics.LoginFailed(LoginFailureReason.AccountChanged);
            await auditService.LogAsync(AuditActions.LoginFailure, userId: user.Id,
                metadata: JsonSerializer.Serialize(new { reason = AccountChangedReason }), ct: CancellationToken.None);
            return Result<LoginOutput>.Failure(ErrorMessages.Auth.LoginInvalidCredentials, ErrorType.Unauthorized);
        }
    }

    /// <inheritdoc />
    public async Task<Result<AuthenticationOutput>> CompleteTwoFactorLoginAsync(
        string challengeToken, string code, bool useCookies, CancellationToken cancellationToken = default)
    {
        var challengeResult = await ReserveChallengeAttemptAsync(challengeToken, TwoFactorMethod.Authenticator, cancellationToken);
        if (!challengeResult.IsSuccess)
        {
            return Result<AuthenticationOutput>.Failure(challengeResult.Error ?? ErrorMessages.TwoFactor.ChallengeNotFound, challengeResult.ErrorType ?? ErrorType.Unauthorized);
        }

        var challenge = challengeResult.Value;
        var user = await userManager.FindByIdAsync(challenge.UserId.ToString());
        if (user is null)
        {
            metrics.TwoFactorFailed(TwoFactorMethod.Authenticator, TwoFactorFailureReason.UserNotFound);
            return Result<AuthenticationOutput>.Failure(ErrorMessages.Auth.UserNotFound, ErrorType.Unauthorized);
        }

        if (await dbContext.IsSignInBlockedAsync(userManager, user))
        {
            return await RejectLockedOutTwoFactorAsync(challenge, TwoFactorMethod.Authenticator, ErrorMessages.TwoFactor.InvalidCode);
        }

        var isValid = await userManager.VerifyTwoFactorTokenAsync(
            user, TokenOptions.DefaultAuthenticatorProvider, code);

        if (!isValid)
        {
            return await RejectWrongCodeAsync(user, TwoFactorMethod.Authenticator, ErrorMessages.TwoFactor.InvalidCode);
        }

        // Two-factor sign-in completes with this check, not when the challenge was issued
        var codeVerifiedAt = timeProvider.GetUtcNow();

        // Not cancellable from here: the code was accepted, so either this request or the one that used the challenge
        // first signs in, and both are audited
        if (!await TryClaimChallengeAsync(challenge))
        {
            return await RejectChallengeAsync(challenge, TwoFactorMethod.Authenticator, TwoFactorFailureReason.ChallengeAlreadyUsed, "challenge_already_used");
        }

        var tokens = await tokenSessionService.GenerateTokensAsync(user, useCookies, challenge.IsRememberMe,
            codeVerifiedAt);
        if (tokens is null)
        {
            return await RejectChallengeAsync(challenge, TwoFactorMethod.Authenticator, TwoFactorFailureReason.AccountChanged, AccountChangedReason);
        }

        await ResetFailedAttemptsAsync(user);
        await auditService.LogAsync(AuditActions.TwoFactorLoginSuccess, userId: user.Id, ct: CancellationToken.None);

        return Result<AuthenticationOutput>.Success(tokens);
    }

    /// <inheritdoc />
    public async Task<Result<AuthenticationOutput>> CompleteTwoFactorRecoveryLoginAsync(
        string challengeToken, string recoveryCode, bool useCookies, CancellationToken cancellationToken = default)
    {
        var challengeResult = await ReserveChallengeAttemptAsync(challengeToken, TwoFactorMethod.RecoveryCode, cancellationToken);
        if (!challengeResult.IsSuccess)
        {
            return Result<AuthenticationOutput>.Failure(challengeResult.Error ?? ErrorMessages.TwoFactor.ChallengeNotFound, challengeResult.ErrorType ?? ErrorType.Unauthorized);
        }

        var challenge = challengeResult.Value;
        var user = await userManager.FindByIdAsync(challenge.UserId.ToString());
        if (user is null)
        {
            metrics.TwoFactorFailed(TwoFactorMethod.RecoveryCode, TwoFactorFailureReason.UserNotFound);
            return Result<AuthenticationOutput>.Failure(ErrorMessages.Auth.UserNotFound, ErrorType.Unauthorized);
        }

        if (await dbContext.IsSignInBlockedAsync(userManager, user))
        {
            return await RejectLockedOutTwoFactorAsync(challenge, TwoFactorMethod.RecoveryCode, ErrorMessages.TwoFactor.RecoveryCodeInvalid);
        }

        var redeemResult = await userManager.RedeemTwoFactorRecoveryCodeAsync(user, recoveryCode);
        if (!redeemResult.Succeeded)
        {
            // Any other failure means that the code was right, but Identity could not save its use
            var isWrongCode = redeemResult.Errors.Any(e => string.Equals(
                e.Code, nameof(IdentityErrorDescriber.RecoveryCodeRedemptionFailed), StringComparison.Ordinal));

            // A parallel use of the same code leaves this one's edit unsaved, which would fail the audit save too
            await DiscardUnsavedUserEditAsync(user);
            if (isWrongCode)
            {
                return await RejectWrongCodeAsync(user, TwoFactorMethod.RecoveryCode, ErrorMessages.TwoFactor.RecoveryCodeInvalid);
            }

            metrics.TwoFactorFailed(TwoFactorMethod.RecoveryCode, TwoFactorFailureReason.CodeNotSaved);
            await auditService.LogAsync(AuditActions.TwoFactorLoginFailure, userId: user.Id, ct: CancellationToken.None);
            return Result<AuthenticationOutput>.Failure(ErrorMessages.TwoFactor.RecoveryCodeInvalid, ErrorType.Unauthorized);
        }

        // Two-factor sign-in completes with this redemption, not when the challenge was issued
        var codeVerifiedAt = timeProvider.GetUtcNow();

        // The code is already spent: audit that first (LogAsync never throws). Nothing below is cancellable.
        await auditService.LogAsync(AuditActions.TwoFactorRecoveryCodeUsed, userId: user.Id, ct: CancellationToken.None);

        if (!await TryClaimChallengeAsync(challenge))
        {
            return await RejectChallengeAsync(challenge, TwoFactorMethod.RecoveryCode, TwoFactorFailureReason.ChallengeAlreadyUsed, "challenge_already_used");
        }

        var tokens = await tokenSessionService.GenerateTokensAsync(user, useCookies, challenge.IsRememberMe,
            codeVerifiedAt);
        if (tokens is null)
        {
            return await RejectChallengeAsync(challenge, TwoFactorMethod.RecoveryCode, TwoFactorFailureReason.AccountChanged, AccountChangedReason);
        }

        await ResetFailedAttemptsAsync(user);
        await auditService.LogAsync(AuditActions.TwoFactorLoginSuccess, userId: user.Id, ct: CancellationToken.None);

        return Result<AuthenticationOutput>.Success(tokens);
    }

    /// <inheritdoc />
    public async Task<Result<Guid>> Register(RegisterInput input, CancellationToken cancellationToken = default)
    {
        var normalizedPhone = PhoneNumberHelper.Normalize(input.PhoneNumber);

        // Identity saves the account and its role separately. Roll both back on failure so a new signup can
        // reuse the email. Each retry starts with a fresh tracker and user because Identity assigns its stamps.
        var enrolment = new InitialWorkspaceEnrolment();
        Guid? committingUserId = null;
        var emailTaken = false;
        // Chosen before anything depends on the email: version 7 ids carry their creation time, and one made later
        // for a taken email would give the answer away
        var userId = Guid.CreateVersion7(timeProvider.GetUtcNow());
        Result<ApplicationUser> creation;
        try
        {
            creation = await dbContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                dbContext.ChangeTracker.Clear();

                // A commit can succeed and still report a transient failure (the connection drops
                // before the acknowledgement arrives). The retry would then fail on the duplicate
                // email, so first check whether the previous attempt's user exists. User and workspace
                // membership commit together, so an existing row is a complete registration.
                if (committingUserId is { } previousUserId
                    && await userManager.FindByIdAsync(previousUserId.ToString()) is { } committedUser)
                {
                    return Result<ApplicationUser>.Success(committedUser);
                }

                var user = new ApplicationUser
                {
                    Id = userId,
                    UserName = input.Email,
                    Email = input.Email,
                    FirstName = input.FirstName,
                    LastName = input.LastName,
                    PhoneNumber = normalizedPhone
                };

                // Default isolation suffices; the InMemory test provider ignores the transaction
                await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
                // Before any Identity write, so the workspace scope precedes every savepoint of this transaction.
                var initialWorkspace = await dbContext.BindInitialWorkspaceAsync(cancellationToken);

                var result = await userManager.CreateAsync(user, input.Password);

                if (!result.Succeeded)
                {
                    // Static client message; details stay server-side (codes only, no PII)
                    logger.LogWarning("Registration rejected by Identity: {ErrorCodes}",
                        string.Join(", ", result.Errors.Select(e => e.Code)));
                    emailTaken = result.Errors.All(e =>
                        e.Code is nameof(IdentityErrorDescriber.DuplicateEmail)
                            or nameof(IdentityErrorDescriber.DuplicateUserName));
                    return Result<ApplicationUser>.Failure(ErrorMessages.Auth.RegistrationInvalid);
                }

                if (initialWorkspace is { } workspaceId && !await enrolment.TryCompleteAsync(
                        dbContext, workspaceId, user.Id, timeProvider.GetUtcNow().UtcDateTime, cancellationToken))
                {
                    logger.LogWarning("Registration gave up waiting for the workspace lock, rolling back");
                    return Result<ApplicationUser>.Failure(ErrorMessages.Auth.RegisterRoleAssignFailed);
                }

                committingUserId = user.Id;
                // Not cancellable: a cancellation during the commit could leave the registration
                // committed without its verification email and audit entry
                await transaction.CommitAsync(CancellationToken.None);

                return Result<ApplicationUser>.Success(user);
            });
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "UserNameIndex"
        })
        {
            // A parallel registration of the same email was saved after Identity checked for duplicates
            logger.LogWarning("Registration rejected: the email was registered by a parallel request");
            emailTaken = true;
            creation = Result<ApplicationUser>.Failure(ErrorMessages.Auth.RegistrationInvalid);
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

            if (emailTaken)
            {
                // Answers like a new account, or the endpoint would tell who has one. Only the owner learns of it.
                // The id belongs to nobody.
                await SendAccountExistsEmailAsync(input.Email);
                return Result<Guid>.Success(userId);
            }

            return Result<Guid>.Failure(creation.Error ?? ErrorMessages.Auth.RegistrationInvalid,
                creation.ErrorType ?? ErrorType.Validation);
        }

        // Side effects run once, after the commit, so a retried attempt can never send a second email.
        // Not cancellable either: the account is committed, so a client abort must not skip them.
        // Audit first (LogAsync never throws): saving the verification token can still fail.
        var registeredUser = creation.Value;

        await auditService.LogAsync(AuditActions.Register, userId: registeredUser.Id, ct: CancellationToken.None);

        if (await CreateVerificationEmailAsync(registeredUser) is { } email)
        {
            await SendVerificationEmailAsync(email);
        }

        return Result<Guid>.Success(registeredUser.Id);
    }

    /// <inheritdoc />
    public async Task<Result> Logout(string? refreshToken = null, CancellationToken cancellationToken = default)
    {
        // An expired access token must not keep the session alive, so the refresh token identifies the user instead.
        // Nothing here observes the request's token: a client that disconnects early is signed out all the same.
        var userId = userContext.UserId
            ?? await tokenSessionService.FindSessionUserIdAsync(refreshToken);

        tokenSessionService.DeleteAuthCookies();

        if (!userId.HasValue)
        {
            return Result.Failure(ErrorMessages.Auth.NotAuthenticated, ErrorType.Unauthorized);
        }

        await auditService.LogAsync(AuditActions.Logout, userId: userId.Value, ct: CancellationToken.None);
        await tokenSessionService.RevokeUserTokensAsync(userId.Value);

        return Result.Success();
    }

    /// <inheritdoc />
    public Task<Result<AuthenticationOutput>> RefreshTokenAsync(
        string refreshToken, bool useCookies = false, CancellationToken cancellationToken = default)
        => tokenSessionService.RefreshTokenAsync(refreshToken, useCookies, cancellationToken);

    /// <inheritdoc />
    public async Task<Result> ChangePasswordAsync(ChangePasswordInput input, CancellationToken cancellationToken = default)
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

        var passwordValid = await userManager.CheckPasswordAsync(user, input.CurrentPassword);

        if (!passwordValid)
        {
            return Result.Failure(ErrorMessages.Auth.PasswordIncorrect);
        }

        var changeResult = await userManager.ChangePasswordAsync(user, input.CurrentPassword, input.NewPassword);

        if (!changeResult.Succeeded)
        {
            logger.LogWarning("Password change rejected by Identity for user '{UserId}': {ErrorCodes}",
                userId.Value, string.Join(", ", changeResult.Errors.Select(e => e.Code)));
            return Result.Failure(ErrorMessages.Auth.PasswordPolicyViolation);
        }

        // Audit first (LogAsync never throws), without the request's token: an event left pending by a cancelled save
        // would be saved by the revocation that follows, and could make it fail. The revocation is not cancellable.
        await auditService.LogAsync(AuditActions.PasswordChange, userId: userId.Value, ct: CancellationToken.None);

        await tokenSessionService.RevokeUserTokensAsync(userId.Value);

        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> ForgotPasswordAsync(string email, CancellationToken cancellationToken = default)
    {
        var startedAt = timeProvider.GetTimestamp();

        await SendPasswordResetIfAccountExistsAsync(email, cancellationToken);

        var remaining = ForgotPasswordMinimumDuration - timeProvider.GetElapsedTime(startedAt);
        if (remaining > TimeSpan.Zero)
        {
            await Task.Delay(remaining, timeProvider, cancellationToken);
        }

        // Always success to prevent user enumeration
        return Result.Success();
    }

    /// <summary>
    /// Emails a password reset link when the address belongs to an account; does nothing otherwise.
    /// </summary>
    private async Task SendPasswordResetIfAccountExistsAsync(string email, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByEmailAsync(email);

        if (user is null)
        {
            return;
        }

        var identityToken = await userManager.GeneratePasswordResetTokenAsync(user);
        var opaqueToken = await emailTokenService.CreateAsync(user.Id, identityToken, EmailTokenPurpose.PasswordReset, cancellationToken);
        var resetUrl = $"{_emailOptions.FrontendBaseUrl.TrimEnd('/')}/reset-password?token={opaqueToken}";

        var model = new ResetPasswordModel(resetUrl, _emailTokenOptions.Lifetime.ToHumanReadable());

        // The reset token is saved: audit first (LogAsync never throws), then send. Neither is cancellable.
        await auditService.LogAsync(AuditActions.PasswordResetRequest, userId: user.Id, ct: CancellationToken.None);

        await templatedEmailSender.SendSafeAsync(EmailTemplateNames.ResetPassword, model, email, CancellationToken.None);
    }

    /// <inheritdoc />
    public async Task<Result> ResetPasswordAsync(ResetPasswordInput input, CancellationToken cancellationToken = default)
    {
        var emailToken = await emailTokenService.ResolveAsync(input.Token, EmailTokenPurpose.PasswordReset, cancellationToken);

        if (emailToken is null)
        {
            return Result.Failure(ErrorMessages.Auth.ResetPasswordFailed);
        }

        var user = await userManager.FindByIdAsync(emailToken.UserId.ToString());

        if (user is null)
        {
            return Result.Failure(ErrorMessages.Auth.ResetPasswordFailed);
        }

        // Setting a password accepts an invitation, whichever reset link was used. Identity saves both together.
        var invitedAt = user.InvitedAt;
        user.InvitedAt = null;
        var resetResult = await userManager.ResetPasswordAsync(user, emailToken.IdentityToken, input.NewPassword);

        if (!resetResult.Succeeded)
        {
            // Nothing was saved, so a later save on the shared context must not clear the invitation
            user.InvitedAt = invitedAt;

            logger.LogWarning("Password reset rejected by Identity for user '{TargetUserId}': {ErrorCodes}",
                user.Id, string.Join(", ", resetResult.Errors.Select(e => e.Code)));

            // Distinguish between invalid token and other Identity errors (e.g., password policy)
            if (resetResult.Errors.Any(e => string.Equals(e.Code, nameof(IdentityErrorDescriber.InvalidToken), StringComparison.Ordinal)))
            {
                return Result.Failure(ErrorMessages.Auth.ResetPasswordTokenInvalid);
            }

            return Result.Failure(ErrorMessages.Auth.PasswordPolicyViolation);
        }

        // The password is already reset: nothing between here and the revocation may observe client cancellation,
        // or a disconnect could leave refresh tokens alive after a reset. Audit first (LogAsync never throws), then
        // consume the email token; sessions are revoked even if that save throws.
        await auditService.LogAsync(AuditActions.PasswordReset, userId: user.Id, ct: CancellationToken.None);

        try
        {
            emailToken.IsUsed = true;
            await dbContext.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Log before the finally: if the revocation throws too, its exception replaces this one.
            logger.LogError(ex, "Failed to mark password reset token as used for user '{TargetUserId}'", user.Id);
            throw;
        }
        finally
        {
            await tokenSessionService.RevokeUserTokensAsync(user.Id);
        }

        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> VerifyEmailAsync(VerifyEmailInput input, CancellationToken cancellationToken = default)
    {
        var emailToken = await emailTokenService.ResolveAsync(input.Token, EmailTokenPurpose.EmailVerification, cancellationToken);

        if (emailToken is null)
        {
            return Result.Failure(ErrorMessages.Auth.EmailVerificationFailed);
        }

        var user = await userManager.FindByIdAsync(emailToken.UserId.ToString());

        if (user is null)
        {
            return Result.Failure(ErrorMessages.Auth.EmailVerificationFailed);
        }

        if (user.EmailConfirmed)
        {
            return Result.Failure(ErrorMessages.Auth.EmailAlreadyVerified);
        }

        var confirmResult = await userManager.ConfirmEmailAsync(user, emailToken.IdentityToken);

        if (!confirmResult.Succeeded)
        {
            return Result.Failure(ErrorMessages.Auth.EmailVerificationFailed);
        }

        // The email is confirmed: audit first (LogAsync never throws), then consume the token. Neither is cancellable.
        await auditService.LogAsync(AuditActions.EmailVerification, userId: user.Id, ct: CancellationToken.None);

        emailToken.IsUsed = true;
        await dbContext.SaveChangesAsync(CancellationToken.None);

        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> ResendVerificationEmailAsync(CancellationToken cancellationToken = default)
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

        if (user.EmailConfirmed)
        {
            return Result.Failure(ErrorMessages.Auth.EmailAlreadyVerified);
        }

        var email = await CreateVerificationEmailAsync(user);

        // The verification token is saved: audit first (LogAsync never throws), then send. Neither is cancellable.
        await auditService.LogAsync(AuditActions.ResendVerificationEmail, userId: userId.Value, ct: CancellationToken.None);

        if (email is { } verificationEmail)
        {
            await SendVerificationEmailAsync(verificationEmail);
        }

        return Result.Success();
    }

    /// <summary>
    /// Whether Identity tried to save the user but another request had changed it first. The user store sets a new
    /// concurrency stamp just before it saves. An edit without one was refused by Identity's validation instead (for
    /// example after the allowed user name characters changed); it stays tracked and is saved with the audit event.
    /// </summary>
    private bool LostUserSaveToAnotherRequest(ApplicationUser user)
    {
        var entry = dbContext.Entry(user);
        var stamp = entry.Property(u => u.ConcurrencyStamp);
        return entry.State == EntityState.Modified && stamp.CurrentValue != stamp.OriginalValue;
    }

    /// <summary>
    /// Checks an accepted password again after the save of its upgraded hash was lost to another request. That request
    /// may have changed the password, or locked or deleted the account, so the reloaded user decides. The upgrade
    /// itself is left to the next sign-in.
    /// </summary>
    private async Task<SignInResult> RecheckAfterLostRehashAsync(ApplicationUser user, string password)
    {
        await DiscardUnsavedUserEditAsync(user);

        var stillValid = dbContext.Entry(user).State != EntityState.Detached
            && !await dbContext.IsSignInBlockedAsync(userManager, user)
            && user.PasswordHash is { } passwordHash
            && userManager.PasswordHasher.VerifyHashedPassword(user, passwordHash, password)
                != PasswordVerificationResult.Failed;

        return stillValid ? SignInResult.Success : SignInResult.Failed;
    }

    /// <summary>
    /// Counts a wrong password again after Identity could not save the failed-access count because another request
    /// changed the user first, so that parallel guesses cannot share one count. Identity leaves the unsaved edit
    /// tracked, where it would also fail the save of the audit event.
    /// </summary>
    /// <returns>
    /// <see cref="SignInResult.LockedOut"/> only when this attempt began the lockout, otherwise
    /// <see cref="SignInResult.Failed"/>.
    /// </returns>
    private async Task<SignInResult> RecoverUnsavedAttemptAsync(ApplicationUser user)
    {
        // Identity answers a correct password with a failure when it cannot save the count reset. That is the only
        // edit that clears the count without starting a lockout, and it is not a wrong guess to count.
        var lockoutEnd = dbContext.Entry(user).Property(u => u.LockoutEnd);
        var passwordWasCorrect = user.AccessFailedCount == 0 && lockoutEnd.CurrentValue == lockoutEnd.OriginalValue;

        await DiscardUnsavedUserEditAsync(user);
        if (passwordWasCorrect)
        {
            return SignInResult.Failed;
        }

        return await CountFailedAttemptAsync(user);
    }

    /// <summary>
    /// Counts a wrong password or two-factor code towards the lockout, again if another request changed the user first.
    /// </summary>
    /// <returns>
    /// <see cref="SignInResult.LockedOut"/> only when this attempt began the lockout, otherwise
    /// <see cref="SignInResult.Failed"/>.
    /// </returns>
    private async Task<SignInResult> CountFailedAttemptAsync(ApplicationUser user)
    {
        for (var attempt = 1; attempt <= MaxCountAttempts; attempt++)
        {
            // Deleted meanwhile, or locked by another attempt, which also emails the owner
            if (dbContext.Entry(user).State == EntityState.Detached || await dbContext.IsSignInBlockedAsync(userManager, user))
            {
                return SignInResult.Failed;
            }

            // When Identity's validation refuses the save, the count stays tracked and is saved with the audit event
            var countResult = await userManager.AccessFailedAsync(user);
            if (countResult.Succeeded || !LostUserSaveToAnotherRequest(user))
            {
                return await userManager.IsLockedOutAsync(user) ? SignInResult.LockedOut : SignInResult.Failed;
            }

            await DiscardUnsavedUserEditAsync(user);
        }

        logger.LogError("Failed sign-in for user {TargetUserId} could not be counted towards the lockout", user.Id);
        return SignInResult.Failed;
    }

    /// <summary>
    /// Clears the failed attempts after a completed two-factor sign-in. Identity does this itself only for a sign-in
    /// that needs no second factor. Runs after the tokens are issued, because a lost save reloads the user, which
    /// would hide a changed security stamp. The count then stays for the next sign-in to clear. Never throws, because the
    /// sign-in is already complete.
    /// </summary>
    private async Task ResetFailedAttemptsAsync(ApplicationUser user)
    {
        try
        {
            await userManager.ResetAccessFailedCountAsync(user);
            if (LostUserSaveToAnotherRequest(user))
            {
                await DiscardUnsavedUserEditAsync(user);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed sign-in attempts of user {TargetUserId} could not be cleared", user.Id);

            // An edit left pending would fail the save of the audit event
            dbContext.Entry(user).State = EntityState.Detached;
        }
    }

    /// <summary>
    /// Drops the edit of a user (and of their recovery codes) that Identity could not save, and reloads the user, so
    /// later saves on the shared context do not fail with it. Does nothing when there is no such edit.
    /// </summary>
    private async Task DiscardUnsavedUserEditAsync(ApplicationUser user)
    {
        foreach (var entry in dbContext.ChangeTracker.Entries<IdentityUserToken<Guid>>()
                     .Where(entry => entry.Entity.UserId == user.Id && entry.State != EntityState.Unchanged)
                     .ToList())
        {
            entry.State = EntityState.Detached;
        }

        var userEntry = dbContext.Entry(user);
        if (userEntry.State == EntityState.Modified)
        {
            await userEntry.ReloadAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Resolves a 2FA challenge token from plaintext, validating it is not expired, used, or locked, and counts the
    /// attempt before the code is checked, so that parallel requests cannot check more codes than the limit allows.
    /// Returns a distinct error for each rejection reason.
    /// </summary>
    private async Task<Result<TwoFactorChallenge>> ReserveChallengeAttemptAsync(
        string plainToken, TwoFactorMethod method, CancellationToken cancellationToken)
    {
        var hashedToken = HashHelper.Sha256(plainToken);
        var challenge = await dbContext.TwoFactorChallenges
            .FirstOrDefaultAsync(c => c.Token == hashedToken, cancellationToken);

        // Ends because a conflict means the challenge was deleted, used, or got closer to the limit
        while (true)
        {
            if (challenge is null
                || dbContext.Entry(challenge).State == EntityState.Detached
                || challenge.IsUsed
                || challenge.ExpiresAt < timeProvider.GetUtcNow().UtcDateTime)
            {
                metrics.TwoFactorFailed(method, challenge is { IsUsed: true }
                    ? TwoFactorFailureReason.ChallengeAlreadyUsed
                    : TwoFactorFailureReason.ChallengeInvalid);

                if (challenge is { IsUsed: true })
                {
                    // Also after a revocation closed the challenge: whoever holds it knew the password
                    await auditService.LogAsync(AuditActions.TwoFactorLoginFailure, userId: challenge.UserId,
                        metadata: JsonSerializer.Serialize(new { reason = "challenge_already_used" }),
                        ct: CancellationToken.None);
                }

                return Result<TwoFactorChallenge>.Failure(ErrorMessages.TwoFactor.ChallengeNotFound, ErrorType.Unauthorized);
            }

            if (challenge.FailedAttempts >= _twoFactorOptions.MaxChallengeAttempts)
            {
                metrics.TwoFactorFailed(method, TwoFactorFailureReason.ChallengeLocked);
                await auditService.LogAsync(AuditActions.TwoFactorLoginFailure, userId: challenge.UserId, ct: CancellationToken.None);
                return Result<TwoFactorChallenge>.Failure(ErrorMessages.TwoFactor.ChallengeLocked, ErrorType.Unauthorized);
            }

            challenge.FailedAttempts++;
            if (await TrySaveChallengeAsync(challenge))
            {
                return Result<TwoFactorChallenge>.Success(challenge);
            }
        }
    }

    /// <summary>
    /// Marks the challenge as used after an accepted code and gives its reserved attempt back.
    /// </summary>
    /// <returns><c>false</c> when another request used the challenge first, so this one must not sign in.</returns>
    private async Task<bool> TryClaimChallengeAsync(TwoFactorChallenge challenge)
    {
        do
        {
            if (challenge.IsUsed || dbContext.Entry(challenge).State == EntityState.Detached)
            {
                return false;
            }

            challenge.IsUsed = true;
            challenge.FailedAttempts--;
        } while (!await TrySaveChallengeAsync(challenge));

        return true;
    }

    /// <summary>
    /// Saves the challenge unless another request changed it first, in which case it is reloaded (or detached if it
    /// was deleted). Not cancellable: a client that disconnects early must not avoid the attempt limit.
    /// </summary>
    private async Task<bool> TrySaveChallengeAsync(TwoFactorChallenge challenge)
    {
        try
        {
            await dbContext.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (DbUpdateConcurrencyException ex) when (ex.Entries.Any(entry => ReferenceEquals(entry.Entity, challenge)))
        {
            await dbContext.Entry(challenge).ReloadAsync(CancellationToken.None);
            return false;
        }
    }

    // The code was accepted, but the challenge was already used (or deleted) when this request tried to claim it, or the
    // account changed before the tokens were saved. Either way the user has to sign in again.
    private async Task<Result<AuthenticationOutput>> RejectChallengeAsync(
        TwoFactorChallenge challenge, TwoFactorMethod method, TwoFactorFailureReason metricReason, string reason)
    {
        metrics.TwoFactorFailed(method, metricReason);
        await auditService.LogAsync(AuditActions.TwoFactorLoginFailure, userId: challenge.UserId,
            metadata: JsonSerializer.Serialize(new { reason }), ct: CancellationToken.None);
        return Result<AuthenticationOutput>.Failure(ErrorMessages.TwoFactor.ChallengeNotFound, ErrorType.Unauthorized);
    }

    // A wrong code counts towards the account lockout like a wrong password, or signing in again with a known password
    // would give an unlimited number of guesses. The answer never tells that the account is now locked.
    private async Task<Result<AuthenticationOutput>> RejectWrongCodeAsync(
        ApplicationUser user, TwoFactorMethod method, Error invalidCodeError)
    {
        var lockoutBegan = (await CountFailedAttemptAsync(user)).IsLockedOut;
        metrics.TwoFactorFailed(method, TwoFactorFailureReason.WrongCode);
        if (lockoutBegan)
        {
            metrics.LockoutTriggered(method == TwoFactorMethod.RecoveryCode ? LockoutMethod.RecoveryCode : LockoutMethod.Authenticator);
        }

        await auditService.LogAsync(AuditActions.TwoFactorLoginFailure, userId: user.Id,
            metadata: lockoutBegan ? JsonSerializer.Serialize(new { reason = "lockout_triggered" }) : null,
            ct: CancellationToken.None);

        if (lockoutBegan)
        {
            await SendAccountLockedEmailAsync(user, CancellationToken.None);
        }

        return Result<AuthenticationOutput>.Failure(invalidCodeError, ErrorType.Unauthorized);
    }

    // Answers and audits like a wrong code. The attempt is already counted, so the challenge limit cannot reveal lockout.
    private async Task<Result<AuthenticationOutput>> RejectLockedOutTwoFactorAsync(
        TwoFactorChallenge challenge, TwoFactorMethod method, Error invalidCodeError)
    {
        metrics.TwoFactorFailed(method, TwoFactorFailureReason.AccountLocked);
        await auditService.LogAsync(AuditActions.TwoFactorLoginFailure, userId: challenge.UserId,
            metadata: JsonSerializer.Serialize(new { reason = "account_locked" }), ct: CancellationToken.None);
        return Result<AuthenticationOutput>.Failure(invalidCodeError, ErrorType.Unauthorized);
    }

    /// <summary>
    /// Verifies the candidate password against a throwaway hash so that the response timing of an
    /// anonymous auth endpoint matches a real password hash and does not reveal account state
    /// (login: unknown, passwordless or locked account). Uses the password
    /// hasher configured in DI (via <see cref="UserManager{TUser}.PasswordHasher"/>) so the
    /// dummy verification always matches the real work factor.
    /// </summary>
    private void BurnDummyPasswordVerification(string password)
    {
        var dummyUser = new ApplicationUser();

        // Benign race: concurrent first calls may compute the hash twice, all results are equivalent
        _dummyPasswordHash ??= userManager.PasswordHasher.HashPassword(dummyUser, Guid.NewGuid().ToString("N"));

        userManager.PasswordHasher.VerifyHashedPassword(dummyUser, _dummyPasswordHash, password);
    }

    /// <summary>
    /// Generates a cryptographically random challenge token as a base64 string.
    /// </summary>
    private static string GenerateChallengeToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes);
    }

    /// <summary>
    /// Saves a verification token for the specified user and builds the email with its confirmation link, or returns
    /// <c>null</c> if the user has no email address. Not cancellable.
    /// </summary>
    private async Task<(string To, VerifyEmailModel Model)?> CreateVerificationEmailAsync(ApplicationUser user)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            logger.LogWarning("Cannot send verification email: user {TargetUserId} has no email address", user.Id);
            return null;
        }

        var identityToken = await userManager.GenerateEmailConfirmationTokenAsync(user);
        var opaqueToken = await emailTokenService.CreateAsync(user.Id, identityToken, EmailTokenPurpose.EmailVerification, CancellationToken.None);
        var verifyUrl = $"{_emailOptions.FrontendBaseUrl.TrimEnd('/')}/verify-email?token={opaqueToken}";

        return (user.Email, new VerifyEmailModel(verifyUrl));
    }

    private Task SendVerificationEmailAsync((string To, VerifyEmailModel Model) email) =>
        templatedEmailSender.SendSafeAsync(EmailTemplateNames.VerifyEmail, email.Model, email.To, CancellationToken.None);

    /// <summary>
    /// Tells the owner of an email that somebody tried to register it again. Not cancellable.
    /// </summary>
    private Task SendAccountExistsEmailAsync(string email)
    {
        var frontendUrl = _emailOptions.FrontendBaseUrl.TrimEnd('/');
        var model = new AccountExistsModel($"{frontendUrl}/login", $"{frontendUrl}/forgot-password");
        return templatedEmailSender.SendSafeAsync(EmailTemplateNames.AccountExists, model, email, CancellationToken.None);
    }

    /// <summary>
    /// Sends the one-time "account temporarily locked" email after a failed sign-in trips the lockout.
    /// </summary>
    private async Task SendAccountLockedEmailAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            logger.LogWarning("Cannot send account locked email: user {TargetUserId} has no email address", user.Id);
            return;
        }

        var forgotPasswordUrl = $"{_emailOptions.FrontendBaseUrl.TrimEnd('/')}/forgot-password";
        var model = new AccountLockedModel(
            userManager.Options.Lockout.DefaultLockoutTimeSpan.ToHumanReadable(), forgotPasswordUrl);
        await templatedEmailSender.SendSafeAsync(EmailTemplateNames.AccountLocked, model, user.Email, cancellationToken);
    }
}
