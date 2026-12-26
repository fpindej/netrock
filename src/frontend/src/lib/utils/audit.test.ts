import { readFileSync } from 'node:fs';
import { afterEach, describe, expect, it } from 'vitest';
import csAudit from '../../messages/cs/audit.json';
import enAudit from '../../messages/en/audit.json';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import {
	AUDIT_ACTIONS,
	AUDIT_TARGET_TYPES,
	formatAuditDate,
	formatAuditDateFull,
	getAuditActionLabel,
	getAuditActionVariant,
	getAuditDescription,
	getAuditTargetTypeLabel
} from './audit';

/**
 * Every action value the backend writes, parsed from `AuditActions.cs` so that a backend action
 * cannot ship without a frontend label: the `frontend` paths filter in `.github/workflows/ci.yml`
 * also matches that file, so a backend-only change to it runs these tests. Renaming the project must
 * rename this path and that filter along with the directory.
 */
const BACKEND_AUDIT_ACTIONS = [
	...readFileSync(
		new URL(
			'../../../../backend/MyProject.Application/Features/Audit/AuditActions.cs',
			import.meta.url
		),
		'utf8'
	).matchAll(/public const string \w+ = "(\w+)";/g)
]
	.map((match) => match[1])
	.filter((action): action is string => action !== undefined);

describe('audit action labels', () => {
	it('parses the backend action constants', () => {
		// Guards the parser: an empty list would make the label checks below pass vacuously
		expect(BACKEND_AUDIT_ACTIONS.length).toBeGreaterThan(40);
		expect(BACKEND_AUDIT_ACTIONS).toContain('LoginSuccess');
		expect(BACKEND_AUDIT_ACTIONS).toContain('AdminRestoreJobs');
	});

	it.each(BACKEND_AUDIT_ACTIONS)('labels backend action %s in every locale', (action) => {
		// An unmapped action falls back to its raw name
		expect(getAuditActionLabel(action)).not.toBe(action);

		const key = `audit_action_${action.charAt(0).toLowerCase()}${action.slice(1)}`;
		expect(enAudit).toHaveProperty(key);
		expect(csAudit).toHaveProperty(key);
	});

	it('lists every backend action in the action filter, once', () => {
		expect([...AUDIT_ACTIONS].sort()).toEqual([...BACKEND_AUDIT_ACTIONS].sort());
	});

	it('falls back to the raw action for an unknown action', () => {
		expect(getAuditActionLabel('SomeFutureAction')).toBe('SomeFutureAction');
	});
});

/** Every target type the backend writes, parsed from `AuditTargetTypes.cs` like the actions. */
const BACKEND_TARGET_TYPES = [
	...readFileSync(
		new URL(
			'../../../../backend/MyProject.Application/Features/Audit/AuditTargetTypes.cs',
			import.meta.url
		),
		'utf8'
	).matchAll(/public const string \w+ = "(\w+)";/g)
]
	.map((match) => match[1])
	.filter((type): type is string => type !== undefined);

describe('audit target types', () => {
	it('lists every backend target type in the target filter', () => {
		expect(BACKEND_TARGET_TYPES).toContain('User');
		expect([...AUDIT_TARGET_TYPES].sort()).toEqual([...BACKEND_TARGET_TYPES].sort());
	});

	it.each(BACKEND_TARGET_TYPES)('labels backend target type %s', (type) => {
		expect(getAuditTargetTypeLabel(type)).not.toBe('');
		const key = `audit_targetType_${type.charAt(0).toLowerCase()}${type.slice(1)}`;
		expect(enAudit).toHaveProperty(key);
		expect(csAudit).toHaveProperty(key);
	});

	it('falls back to the raw value for an unknown target type', () => {
		expect(getAuditTargetTypeLabel('Tenant')).toBe('Tenant');
	});
});

describe('platform job actions', () => {
	it.each([
		['AdminTriggerJob', 'Job triggered', 'warning'],
		['AdminPauseJob', 'Job paused', 'warning'],
		['AdminResumeJob', 'Job resumed', 'success'],
		['AdminRemoveJob', 'Job deleted', 'destructive'],
		// A restore that fails part-way is recorded too, so the variant must not claim success
		['AdminRestoreJobs', 'Jobs restored', 'warning']
	] as const)('labels %s as "%s" with the %s variant', (action, label, variant) => {
		expect(getAuditActionLabel(action)).toBe(label);
		expect(getAuditActionVariant(action)).toBe(variant);
	});

	it.each(['AdminTriggerJob', 'AdminPauseJob', 'AdminResumeJob', 'AdminRemoveJob'])(
		'describes %s by its job',
		(action) => {
			const metadata = JSON.stringify({
				jobId: 'expired-refresh-token-cleanup',
				authorityScope: 'platform'
			});

			expect(getAuditDescription(action, metadata)).toBe('Job: expired-refresh-token-cleanup');
		}
	);

	it('describes a restore by the number of job definitions it re-registered', () => {
		const metadata = JSON.stringify({
			definitionCount: 3,
			success: true,
			authorityScope: 'platform'
		});

		expect(getAuditDescription('AdminRestoreJobs', metadata)).toBe('Job definitions: 3');
	});

	it('marks a restore that failed part-way as incomplete', () => {
		const metadata = JSON.stringify({
			definitionCount: 1,
			success: false,
			authorityScope: 'platform'
		});

		expect(getAuditDescription('AdminRestoreJobs', metadata)).toBe(
			'Job definitions: 1 (restore incomplete)'
		);
	});
});

describe('platform permission revocation', () => {
	it('labels SystemRevokePlatformPermissions with the warning variant of other role changes', () => {
		expect(getAuditActionLabel('SystemRevokePlatformPermissions')).toBe(
			'Platform permissions revoked'
		);
		expect(getAuditActionVariant('SystemRevokePlatformPermissions')).toBe('warning');
	});
});

describe('getAuditDescription', () => {
	it.each([
		['AdminTriggerJob', { jobId: 'cleanup', authorityScope: 'platform' }],
		['AdminRestoreJobs', { definitionCount: 2, success: true, authorityScope: 'platform' }],
		['AdminUpdateOAuthProvider', { provider: 'Google', enabled: true, authorityScope: 'platform' }],
		['AdminTestOAuthProvider', { provider: 'GitHub', success: false, authorityScope: 'platform' }]
	])('never prints the authority scope of %s', (action, metadata) => {
		const description = getAuditDescription(action, JSON.stringify(metadata));

		expect(description).toBeDefined();
		expect(description).not.toContain('authorityScope');
		expect(description).not.toContain('platform');
	});

	it('keeps the OAuth provider description it had before the authority scope', () => {
		const metadata = JSON.stringify({
			provider: 'Google',
			enabled: true,
			authorityScope: 'platform'
		});

		expect(getAuditDescription('AdminUpdateOAuthProvider', metadata)).toBe(
			'provider: Google, enabled: true'
		);
	});

	it('returns no description when the authority scope is all the metadata holds', () => {
		expect(
			getAuditDescription('AdminTriggerJob', JSON.stringify({ authorityScope: 'platform' }))
		).toBeUndefined();
	});

	it('describes role events by their role', () => {
		expect(getAuditDescription('AdminAssignRole', JSON.stringify({ role: 'Admin' }))).toBe(
			'Role: Admin'
		);
	});

	it('returns no description without metadata and the raw value for non-JSON metadata', () => {
		expect(getAuditDescription('Logout', null)).toBeUndefined();
		expect(getAuditDescription('Logout', 'not json')).toBe('not json');
	});
});

describe('audit date formatting', () => {
	// Midday UTC keeps the calendar day the same in every common test timezone
	const DATE = '2026-03-15T12:00:00Z';
	const originalGetLocale = getLocale;

	afterEach(() => {
		overwriteGetLocale(originalGetLocale);
	});

	it('formats in the app language, not the runtime default', () => {
		overwriteGetLocale(() => 'en');
		expect(formatAuditDate(DATE)).toContain('Mar 15');
		expect(formatAuditDateFull(DATE)).toContain('3/15/2026');

		overwriteGetLocale(() => 'cs');
		expect(formatAuditDate(DATE)).toContain('15. 3.');
		expect(formatAuditDate(DATE)).not.toContain('Mar');
		expect(formatAuditDateFull(DATE)).toContain('15. 3. 2026');
	});
});
