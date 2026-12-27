using System.Reflection;

namespace MyProject.Application.Features.Audit;

/// <summary>
/// Defines all audit action constants used to classify audit events.
/// </summary>
public static class AuditActions
{
    /// <summary>Successful user login.</summary>
    public const string LoginSuccess = "LoginSuccess";

    /// <summary>Failed login attempt (wrong credentials or unknown email).</summary>
    public const string LoginFailure = "LoginFailure";

    /// <summary>User logged out.</summary>
    public const string Logout = "Logout";

    /// <summary>New user registration.</summary>
    public const string Register = "Register";

    /// <summary>User changed their own password.</summary>
    public const string PasswordChange = "PasswordChange";

    /// <summary>User requested a password reset email.</summary>
    public const string PasswordResetRequest = "PasswordResetRequest";

    /// <summary>User reset their password via email link.</summary>
    public const string PasswordReset = "PasswordReset";

    /// <summary>User verified their email address.</summary>
    public const string EmailVerification = "EmailVerification";

    /// <summary>User requested a new verification email.</summary>
    public const string ResendVerificationEmail = "ResendVerificationEmail";

    /// <summary>User updated their profile.</summary>
    public const string ProfileUpdate = "ProfileUpdate";

    /// <summary>User deleted their own account.</summary>
    public const string AccountDeletion = "AccountDeletion";

    /// <summary>Admin created a new user account.</summary>
    public const string AdminCreateUser = "AdminCreateUser";

    /// <summary>Admin locked a user account.</summary>
    public const string AdminLockUser = "AdminLockUser";

    /// <summary>Admin unlocked a user account.</summary>
    public const string AdminUnlockUser = "AdminUnlockUser";

    /// <summary>
    /// A platform operator released the administrative lock of another platform operator (peer recovery). Metadata
    /// carries the released <c>lockId</c>.
    /// </summary>
    public const string AdminRecoverPlatformOperator = "AdminRecoverPlatformOperator";

    /// <summary>Pending workspace created by a platform operator.</summary>
    public const string AdminCreateWorkspace = "AdminCreateWorkspace";

    /// <summary>Offline transition to multiple workspaces. Staff details stay on the stored receipt.</summary>
    public const string AdminEnableMultipleWorkspaces = "AdminEnableMultipleWorkspaces";

    /// <summary>Workspace ownership offered by a platform operator.</summary>
    public const string AdminIssueWorkspaceOwnerOffer = "AdminIssueWorkspaceOwnerOffer";

    /// <summary>Workspace ownership offer cancelled by a platform operator.</summary>
    public const string AdminCancelWorkspaceOwnerOffer = "AdminCancelWorkspaceOwnerOffer";

    /// <summary>Active workspace suspended by a platform operator. Members, roles and offers are unchanged.</summary>
    public const string AdminSuspendWorkspace = "AdminSuspendWorkspace";

    /// <summary>Suspended workspace resumed by a platform operator. Members, roles and offers are unchanged.</summary>
    public const string AdminResumeWorkspace = "AdminResumeWorkspace";

    /// <summary>
    /// A platform operator opened time-limited diagnostic access to a workspace. The event shares its identifier with
    /// the grant. Metadata carries <c>tenantId</c> and the fixed <c>reason</c>.
    /// </summary>
    public const string AdminStartWorkspaceSupport = "AdminStartWorkspaceSupport";

    /// <summary>A platform operator ended their own diagnostic access. Metadata carries <c>tenantId</c> and <c>grantId</c>.</summary>
    public const string AdminExitWorkspaceSupport = "AdminExitWorkspaceSupport";

    /// <summary>
    /// A platform operator revoked another operator's diagnostic access. Metadata carries <c>tenantId</c> and
    /// <c>grantId</c>.
    /// </summary>
    public const string AdminRevokeWorkspaceSupport = "AdminRevokeWorkspaceSupport";

    /// <summary>
    /// Diagnostic access reached its deadline and was closed, by the system or on the next change by an operator.
    /// Metadata carries <c>tenantId</c> and <c>grantId</c>.
    /// </summary>
    public const string ExpireWorkspaceSupport = "ExpireWorkspaceSupport";

    /// <summary>Admin deleted a user account.</summary>
    public const string AdminDeleteUser = "AdminDeleteUser";

    /// <summary>Admin manually verified a user's email.</summary>
    public const string AdminVerifyEmail = "AdminVerifyEmail";

    /// <summary>Admin sent a password reset email to a user.</summary>
    public const string AdminSendPasswordReset = "AdminSendPasswordReset";

    /// <summary>Admin assigned a role to a user.</summary>
    public const string AdminAssignRole = "AdminAssignRole";

    /// <summary>Admin removed a role from a user.</summary>
    public const string AdminRemoveRole = "AdminRemoveRole";

    /// <summary>Admin disabled two-factor authentication for a user.</summary>
    public const string AdminDisableTwoFactor = "AdminDisableTwoFactor";

    /// <summary>Admin created a new role.</summary>
    public const string AdminCreateRole = "AdminCreateRole";

    /// <summary>Admin updated a role.</summary>
    public const string AdminUpdateRole = "AdminUpdateRole";

    /// <summary>Admin deleted a role.</summary>
    public const string AdminDeleteRole = "AdminDeleteRole";

    /// <summary>Admin updated role permissions.</summary>
    public const string AdminSetRolePermissions = "AdminSetRolePermissions";

    /// <summary>
    /// The system revoked platform-scope permissions from a tenant-scope role at startup, because
    /// tenant-scope roles cannot hold platform permissions. They were granted before roles had a
    /// scope, so the role's holders may have used them until this revocation. Recorded without an
    /// acting user; the metadata names the role and the revoked permissions.
    /// </summary>
    public const string SystemRevokePlatformPermissions = "SystemRevokePlatformPermissions";

    /// <summary>User uploaded an avatar image.</summary>
    public const string AvatarUpload = "AvatarUpload";

    /// <summary>User removed their avatar image.</summary>
    public const string AvatarRemove = "AvatarRemove";

    /// <summary>User enabled two-factor authentication.</summary>
    public const string TwoFactorEnabled = "TwoFactorEnabled";

    /// <summary>User disabled two-factor authentication.</summary>
    public const string TwoFactorDisabled = "TwoFactorDisabled";

    /// <summary>Successful two-factor login.</summary>
    public const string TwoFactorLoginSuccess = "TwoFactorLoginSuccess";

    /// <summary>Failed two-factor login attempt.</summary>
    public const string TwoFactorLoginFailure = "TwoFactorLoginFailure";

    /// <summary>User regenerated their two-factor recovery codes.</summary>
    public const string TwoFactorRecoveryCodesRegenerated = "TwoFactorRecoveryCodesRegenerated";

    /// <summary>User used a recovery code to log in.</summary>
    public const string TwoFactorRecoveryCodeUsed = "TwoFactorRecoveryCodeUsed";

    /// <summary>Successful login via external OAuth2 provider.</summary>
    public const string ExternalLoginSuccess = "ExternalLoginSuccess";

    /// <summary>Failed login attempt via external OAuth2 provider.</summary>
    public const string ExternalLoginFailure = "ExternalLoginFailure";

    /// <summary>External OAuth2 account linked to existing user.</summary>
    public const string ExternalAccountLinked = "ExternalAccountLinked";

    /// <summary>External OAuth2 account unlinked from user.</summary>
    public const string ExternalAccountUnlinked = "ExternalAccountUnlinked";

    /// <summary>New user account created via external OAuth2 provider.</summary>
    public const string ExternalAccountCreated = "ExternalAccountCreated";

    /// <summary>User set an initial password (previously passwordless OAuth account).</summary>
    public const string PasswordSet = "PasswordSet";

    /// <summary>Admin created or updated an OAuth provider configuration.</summary>
    public const string AdminUpdateOAuthProvider = "AdminUpdateOAuthProvider";

    /// <summary>Admin tested an OAuth provider's credentials.</summary>
    public const string AdminTestOAuthProvider = "AdminTestOAuthProvider";

    /// <summary>Admin turned the assistant on with the runtime switch.</summary>
    public const string AdminEnableAssistant = "AdminEnableAssistant";

    /// <summary>Admin turned the assistant off with the runtime switch.</summary>
    public const string AdminDisableAssistant = "AdminDisableAssistant";

    /// <summary>Platform connection, credential or quota change.</summary>
    public const string AdminConfigureAssistant = "AdminConfigureAssistant";

    /// <summary>Aggregate deployment count without a question or user identifier.</summary>
    public const string AssistantUsage = "AssistantUsage";
    /// <summary>Personal assistant credential changed.</summary>
    public const string AssistantPersonalKeyChanged = "AssistantPersonalKeyChanged";

    /// <summary>A user asked the assistant to prepare a sensitive action for explicit approval.</summary>
    public const string AssistantProposeAction = "AssistantProposeAction";

    /// <summary>A user confirmed an assistant action proposal; metadata records the outcome.</summary>
    public const string AssistantConfirmAction = "AssistantConfirmAction";

    /// <summary>Admin manually triggered an immediate run of a recurring job.</summary>
    public const string AdminTriggerJob = "AdminTriggerJob";

    /// <summary>Admin paused a recurring job's schedule.</summary>
    public const string AdminPauseJob = "AdminPauseJob";

    /// <summary>Admin resumed a paused recurring job's schedule.</summary>
    public const string AdminResumeJob = "AdminResumeJob";

    /// <summary>Admin removed a recurring job from the scheduler.</summary>
    public const string AdminRemoveJob = "AdminRemoveJob";

    /// <summary>Admin re-registered recurring job definitions (all unless the restore failed part-way).</summary>
    public const string AdminRestoreJobs = "AdminRestoreJobs";

    /// <summary>
    /// Every action value, discovered from the constants above (ordinal). Used to validate action filters.
    /// </summary>
    public static readonly IReadOnlySet<string> All = typeof(AuditActions)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f is { IsLiteral: true, IsInitOnly: false } && f.FieldType == typeof(string))
        .Select(f => (string)f.GetRawConstantValue()!)
        .ToHashSet(StringComparer.Ordinal);
}
