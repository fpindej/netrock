namespace MyProject.Application.Features.Email;

/// <summary>
/// Constants for email template names used by <see cref="IEmailTemplateRenderer"/> and <see cref="ITemplatedEmailSender"/>.
/// </summary>
public static class EmailTemplateNames
{
    /// <summary>Email verification sent after registration.</summary>
    public const string VerifyEmail = "verify-email";

    /// <summary>Notification that somebody tried to register an email that already has an account.</summary>
    public const string AccountExists = "account-exists";

    /// <summary>Password reset requested by the user.</summary>
    public const string ResetPassword = "reset-password";

    /// <summary>Password reset initiated by an administrator.</summary>
    public const string AdminResetPassword = "admin-reset-password";

    /// <summary>Invitation to set a password for a newly created account.</summary>
    public const string Invitation = "invitation";

    /// <summary>Notification that an admin disabled two-factor authentication.</summary>
    public const string AdminDisableTwoFactor = "admin-disable-2fa";

    /// <summary>Notification that repeated failed sign-ins temporarily locked the account.</summary>
    public const string AccountLocked = "account-locked";

    /// <summary>Notification that an administrator locked the account.</summary>
    public const string AdminLockAccount = "admin-lock-account";
}
