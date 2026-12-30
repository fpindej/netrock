namespace MyProject.Application.Features.Email.Models;

/// <summary>
/// Model for the verify-email template. Exposed as <c>verify_url</c> in Liquid.
/// </summary>
/// <param name="VerifyUrl">The email verification URL.</param>
public record VerifyEmailModel(string VerifyUrl);

/// <summary>
/// Model for the account-exists template, sent when somebody tries to register an email that already has an account.
/// Exposed as <c>login_url</c> and <c>forgot_password_url</c> in Liquid.
/// </summary>
/// <param name="LoginUrl">The URL of the sign-in page.</param>
/// <param name="ForgotPasswordUrl">The URL of the forgot-password page.</param>
public record AccountExistsModel(string LoginUrl, string ForgotPasswordUrl);

/// <summary>
/// Model for the reset-password template. Exposed as <c>reset_url</c> and <c>expiration</c> in Liquid.
/// </summary>
/// <param name="ResetUrl">The password reset URL.</param>
/// <param name="Expiration">Human-readable token expiration (e.g. "24 hours").</param>
public record ResetPasswordModel(string ResetUrl, string Expiration);

/// <summary>
/// Model for the admin-reset-password template. Exposed as <c>reset_url</c> and <c>expiration</c> in Liquid.
/// </summary>
/// <param name="ResetUrl">The password reset URL.</param>
/// <param name="Expiration">Human-readable token expiration (e.g. "24 hours").</param>
public record AdminResetPasswordModel(string ResetUrl, string Expiration);

/// <summary>
/// Model for the invitation template. Exposed as <c>set_password_url</c> and <c>expiration</c> in Liquid.
/// </summary>
/// <param name="SetPasswordUrl">The set-password URL for the invited user.</param>
/// <param name="Expiration">Human-readable token expiration (e.g. "24 hours").</param>
public record InvitationModel(string SetPasswordUrl, string Expiration);

/// <summary>
/// Model for the admin-disable-2fa template. Exposed as <c>user_name</c> and <c>reason</c> in Liquid.
/// </summary>
/// <param name="UserName">The display name or email of the affected user.</param>
/// <param name="Reason">Optional admin-provided reason for disabling 2FA.</param>
public record AdminDisableTwoFactorModel(string UserName, string? Reason);

/// <summary>
/// Model for the account-locked template, sent once when repeated failed sign-ins lock the account.
/// Exposed as <c>lockout_duration</c> and <c>forgot_password_url</c> in Liquid.
/// </summary>
/// <param name="LockoutDuration">Human-readable lockout duration (e.g. "5 minutes").</param>
/// <param name="ForgotPasswordUrl">The URL of the forgot-password page.</param>
public record AccountLockedModel(string LockoutDuration, string ForgotPasswordUrl);

/// <summary>
/// Model for the admin-lock-account template, sent when an administrator locks the account.
/// The template needs no values beyond <c>app_name</c>, so the model exposes none.
/// </summary>
public record AdminLockAccountModel;
