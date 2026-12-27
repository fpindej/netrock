import * as m from '#lib/paraglide/messages';
import { getLocale } from '#lib/paraglide/runtime';

type TimelineVariant = 'default' | 'success' | 'destructive' | 'warning';

/**
 * Metadata keys that descriptions never print. `authorityScope` marks platform actions (jobs,
 * OAuth providers) for auditors and API clients; its raw value means nothing in a timeline.
 */
const HIDDEN_METADATA_KEYS: ReadonlySet<string> = new Set(['authorityScope']);

/**
 * Every audit action the backend writes, in the order the action filter lists them. Pinned to
 * `AuditActions.cs` by `audit.test.ts`, so an action added there must be added here too.
 */
export const AUDIT_ACTIONS: readonly string[] = [
	'LoginSuccess',
	'LoginFailure',
	'Logout',
	'Register',
	'PasswordChange',
	'PasswordResetRequest',
	'PasswordReset',
	'EmailVerification',
	'ResendVerificationEmail',
	'ProfileUpdate',
	'AccountDeletion',
	'AdminCreateUser',
	'AdminLockUser',
	'AdminUnlockUser',
	'AdminRecoverPlatformOperator',
	'AdminCreateWorkspace',
	'AdminEnableMultipleWorkspaces',
	'AdminIssueWorkspaceOwnerOffer',
	'AdminCancelWorkspaceOwnerOffer',
	'AdminSuspendWorkspace',
	'AdminResumeWorkspace',
	'AdminStartWorkspaceSupport',
	'AdminExitWorkspaceSupport',
	'AdminRevokeWorkspaceSupport',
	'ExpireWorkspaceSupport',
	'AdminDeleteUser',
	'AdminVerifyEmail',
	'AdminSendPasswordReset',
	'AdminAssignRole',
	'AdminRemoveRole',
	'AdminCreateRole',
	'AdminUpdateRole',
	'AdminDeleteRole',
	'AdminSetRolePermissions',
	'SystemRevokePlatformPermissions',
	'AvatarUpload',
	'AvatarRemove',
	'TwoFactorEnabled',
	'TwoFactorDisabled',
	'TwoFactorLoginSuccess',
	'TwoFactorLoginFailure',
	'TwoFactorRecoveryCodesRegenerated',
	'TwoFactorRecoveryCodeUsed',
	'ExternalLoginSuccess',
	'ExternalLoginFailure',
	'ExternalAccountLinked',
	'ExternalAccountUnlinked',
	'ExternalAccountCreated',
	'AdminUpdateOAuthProvider',
	'AdminTestOAuthProvider',
	'AdminConfigureAssistant',
	'AssistantPersonalKeyChanged',
	'AssistantProposeAction',
	'AssistantConfirmAction',
	'AssistantUsage',
	'AdminEnableAssistant',
	'AdminDisableAssistant',
	'AdminTriggerJob',
	'AdminPauseJob',
	'AdminResumeJob',
	'AdminRemoveJob',
	'AdminRestoreJobs',
	'AdminDisableTwoFactor',
	'PasswordSet'
];

/** Every audit target type the backend writes (`AuditTargetTypes.cs`). */
export const AUDIT_TARGET_TYPES: readonly string[] = ['User', 'Role'];

/** Label of an audit target type, or the raw value for a type this client does not know. */
export function getAuditTargetTypeLabel(targetType: string): string {
	switch (targetType) {
		case 'User':
			return m.audit_targetType_user();
		case 'Role':
			return m.audit_targetType_role();
		default:
			return targetType;
	}
}

export function getAuditActionLabel(action: string): string {
	switch (action) {
		case 'LoginSuccess':
			return m.audit_action_loginSuccess();
		case 'LoginFailure':
			return m.audit_action_loginFailure();
		case 'Logout':
			return m.audit_action_logout();
		case 'Register':
			return m.audit_action_register();
		case 'PasswordChange':
			return m.audit_action_passwordChange();
		case 'PasswordResetRequest':
			return m.audit_action_passwordResetRequest();
		case 'PasswordReset':
			return m.audit_action_passwordReset();
		case 'EmailVerification':
			return m.audit_action_emailVerification();
		case 'ResendVerificationEmail':
			return m.audit_action_resendVerificationEmail();
		case 'ProfileUpdate':
			return m.audit_action_profileUpdate();
		case 'AccountDeletion':
			return m.audit_action_accountDeletion();
		case 'AdminCreateUser':
			return m.audit_action_adminCreateUser();
		case 'AdminLockUser':
			return m.audit_action_adminLockUser();
		case 'AdminUnlockUser':
			return m.audit_action_adminUnlockUser();
		case 'AdminRecoverPlatformOperator':
			return m.audit_action_adminRecoverPlatformOperator();
		case 'AdminEnableMultipleWorkspaces':
			return m.audit_action_adminEnableMultipleWorkspaces();
		case 'AdminCreateWorkspace':
			return m.audit_action_adminCreateWorkspace();
		case 'AdminIssueWorkspaceOwnerOffer':
			return m.audit_action_adminIssueWorkspaceOwnerOffer();
		case 'AdminCancelWorkspaceOwnerOffer':
			return m.audit_action_adminCancelWorkspaceOwnerOffer();
		case 'AdminSuspendWorkspace':
			return m.audit_action_adminSuspendWorkspace();
		case 'AdminResumeWorkspace':
			return m.audit_action_adminResumeWorkspace();
		case 'AdminStartWorkspaceSupport':
			return m.audit_action_adminStartWorkspaceSupport();
		case 'AdminExitWorkspaceSupport':
			return m.audit_action_adminExitWorkspaceSupport();
		case 'AdminRevokeWorkspaceSupport':
			return m.audit_action_adminRevokeWorkspaceSupport();
		case 'ExpireWorkspaceSupport':
			return m.audit_action_expireWorkspaceSupport();
		case 'AdminDeleteUser':
			return m.audit_action_adminDeleteUser();
		case 'AdminVerifyEmail':
			return m.audit_action_adminVerifyEmail();
		case 'AdminSendPasswordReset':
			return m.audit_action_adminSendPasswordReset();
		case 'AdminAssignRole':
			return m.audit_action_adminAssignRole();
		case 'AdminRemoveRole':
			return m.audit_action_adminRemoveRole();
		case 'AdminCreateRole':
			return m.audit_action_adminCreateRole();
		case 'AdminUpdateRole':
			return m.audit_action_adminUpdateRole();
		case 'AdminDeleteRole':
			return m.audit_action_adminDeleteRole();
		case 'AdminSetRolePermissions':
			return m.audit_action_adminSetRolePermissions();
		case 'SystemRevokePlatformPermissions':
			return m.audit_action_systemRevokePlatformPermissions();
		case 'AvatarUpload':
			return m.audit_action_avatarUpload();
		case 'AvatarRemove':
			return m.audit_action_avatarRemove();
		case 'TwoFactorEnabled':
			return m.audit_action_twoFactorEnabled();
		case 'TwoFactorDisabled':
			return m.audit_action_twoFactorDisabled();
		case 'TwoFactorLoginSuccess':
			return m.audit_action_twoFactorLoginSuccess();
		case 'TwoFactorLoginFailure':
			return m.audit_action_twoFactorLoginFailure();
		case 'TwoFactorRecoveryCodesRegenerated':
			return m.audit_action_twoFactorRecoveryCodesRegenerated();
		case 'TwoFactorRecoveryCodeUsed':
			return m.audit_action_twoFactorRecoveryCodeUsed();
		case 'ExternalLoginSuccess':
			return m.audit_action_externalLoginSuccess();
		case 'ExternalLoginFailure':
			return m.audit_action_externalLoginFailure();
		case 'ExternalAccountLinked':
			return m.audit_action_externalAccountLinked();
		case 'ExternalAccountUnlinked':
			return m.audit_action_externalAccountUnlinked();
		case 'ExternalAccountCreated':
			return m.audit_action_externalAccountCreated();
		case 'AdminUpdateOAuthProvider':
			return m.audit_action_adminUpdateOAuthProvider();
		case 'AdminTestOAuthProvider':
			return m.audit_action_adminTestOAuthProvider();
		case 'AdminConfigureAssistant':
			return m.audit_action_adminConfigureAssistant();
		case 'AssistantPersonalKeyChanged':
			return m.audit_action_assistantPersonalKeyChanged();
		case 'AssistantProposeAction':
			return m.audit_action_assistantProposeAction();
		case 'AssistantConfirmAction':
			return m.audit_action_assistantConfirmAction();
		case 'AssistantUsage':
			return m.audit_action_assistantUsage();
		case 'AdminEnableAssistant':
			return m.audit_action_adminEnableAssistant();
		case 'AdminDisableAssistant':
			return m.audit_action_adminDisableAssistant();
		case 'AdminTriggerJob':
			return m.audit_action_adminTriggerJob();
		case 'AdminPauseJob':
			return m.audit_action_adminPauseJob();
		case 'AdminResumeJob':
			return m.audit_action_adminResumeJob();
		case 'AdminRemoveJob':
			return m.audit_action_adminRemoveJob();
		case 'AdminRestoreJobs':
			return m.audit_action_adminRestoreJobs();
		case 'AdminDisableTwoFactor':
			return m.audit_action_adminDisableTwoFactor();
		case 'PasswordSet':
			return m.audit_action_passwordSet();
		default:
			return action;
	}
}

/**
 * Timeline variant of an audit action. Actions that record their outcome in `success` metadata
 * (an OAuth provider test; a job restore, which is recorded even when it fails part-way) are
 * `warning` whatever the outcome, so a failed attempt never shows as a success.
 */
export function getAuditActionVariant(action: string): TimelineVariant {
	switch (action) {
		case 'LoginSuccess':
		case 'Register':
		case 'EmailVerification':
		case 'AdminUnlockUser':
		case 'AdminRecoverPlatformOperator':
		case 'TwoFactorEnabled':
		case 'TwoFactorLoginSuccess':
		case 'ExternalLoginSuccess':
		case 'ExternalAccountCreated':
		case 'PasswordSet':
		case 'AdminResumeJob':
			return 'success';
		case 'LoginFailure':
		case 'AccountDeletion':
		case 'AdminDeleteUser':
		case 'AdminDeleteRole':
		case 'AdminRemoveJob':
		case 'AdminLockUser':
		case 'AdminDisableTwoFactor':
		case 'TwoFactorLoginFailure':
		case 'TwoFactorDisabled':
		case 'ExternalLoginFailure':
			return 'destructive';
		case 'AdminCreateUser':
		case 'AdminVerifyEmail':
		case 'AdminSendPasswordReset':
		case 'AdminAssignRole':
		case 'AdminRemoveRole':
		case 'AdminCreateRole':
		case 'AdminUpdateRole':
		case 'AdminSetRolePermissions':
		case 'SystemRevokePlatformPermissions':
		case 'AvatarUpload':
		case 'AvatarRemove':
		case 'TwoFactorRecoveryCodesRegenerated':
		case 'TwoFactorRecoveryCodeUsed':
		case 'ExternalAccountLinked':
		case 'ExternalAccountUnlinked':
		case 'AdminUpdateOAuthProvider':
		case 'AdminTestOAuthProvider':
		case 'AdminConfigureAssistant':
		case 'AssistantPersonalKeyChanged':
		case 'AssistantProposeAction':
		case 'AssistantConfirmAction':
		case 'AssistantUsage':
		case 'AdminEnableAssistant':
		case 'AdminDisableAssistant':
		case 'AdminRestoreJobs':
		case 'AdminTriggerJob':
		case 'AdminPauseJob':
			return 'warning';
		default:
			return 'default';
	}
}

/** Short audit timestamp (month, day and time) in the app language. */
export function formatAuditDate(date: string, timeZone?: 'UTC'): string {
	return (
		new Date(date).toLocaleString(getLocale(), {
			timeZone,
			month: 'short',
			day: 'numeric',
			hour: '2-digit',
			minute: '2-digit'
		}) + (timeZone ? ' UTC' : '')
	);
}

/** Full audit date and time in the app language. */
export function formatAuditDateFull(date: string, timeZone?: 'UTC'): string {
	return new Date(date).toLocaleString(getLocale(), { timeZone }) + (timeZone ? ' UTC' : '');
}

export function getAuditDescription(
	_action: string,
	metadata: string | null | undefined
): string | undefined {
	if (!metadata) return undefined;

	try {
		const parsed = JSON.parse(metadata) as Record<string, unknown>;

		if (parsed['Role'] || parsed['role']) {
			return m.audit_desc_role({ role: String(parsed['Role'] ?? parsed['role']) });
		}

		const jobId = parsed['jobId'];
		if (typeof jobId === 'string') {
			return m.audit_desc_job({ job: jobId });
		}

		const definitionCount = parsed['definitionCount'];
		if (typeof definitionCount === 'number') {
			// A restore that failed part-way records the definitions re-registered before the failure
			return parsed['success'] === false
				? m.audit_desc_jobDefinitionsIncomplete({ count: definitionCount })
				: m.audit_desc_jobDefinitions({ count: definitionCount });
		}

		const keys = Object.keys(parsed).filter((k) => !HIDDEN_METADATA_KEYS.has(k));
		if (keys.length > 0) {
			return keys.map((k) => `${k}: ${String(parsed[k])}`).join(', ');
		}
	} catch {
		return metadata;
	}

	return undefined;
}
