import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import type {
	AdminUser,
	AssignableRole,
	AssignedRole,
	UserRoleAssignment
} from '#lib/types/index.ts';
import { createCooldown } from '#lib/state/index.ts';
import AssignRoleSelect from './AssignRoleSelect.svelte';
import OpenAssignRoleOptions from './test-fixtures/OpenAssignRoleOptions.svelte';
import CurrentRoleRow from './CurrentRoleRow.svelte';
import RankRelationBanner from './RankRelationBanner.svelte';
import RoleManagement from './RoleManagement.svelte';
import UserDetailCards from './UserDetailCards.svelte';
import UserManagementCard from './UserManagementCard.svelte';

// Server-render contracts for the user detail role assignment (#603). Every lock and action
// comes from the role-assignment read model; these pin that the markup follows its flags.
// Layout (no horizontal scroll at 375px, dark mode) needs a real browser.

const USER: AdminUser = {
	id: 'target',
	username: 'target@example.com',
	email: 'target@example.com',
	hasAvatar: false,
	emailConfirmed: true,
	lockoutEnabled: false,
	accessFailedCount: 0,
	isLockedOut: false,
	twoFactorEnabled: false,
	roles: ['Compliance Reviewer', 'User']
};

/** The opening tag of the element carrying `attribute` (class values may contain `>`). */
function tagWith(body: string, attribute: string): string {
	const index = body.indexOf(attribute);
	expect(index, attribute).toBeGreaterThan(-1);
	const start = body.lastIndexOf('<', body.lastIndexOf(' class="', index));
	return body.slice(start, body.indexOf('type="button"', index) + 1 || undefined);
}

/** Creates a role the user holds: removable unless overridden. */
function makeAssigned(name: string, rank: number, overrides: Partial<AssignedRole> = {}) {
	return {
		id: `id-${name}`,
		name,
		rank,
		scope: 'Tenant',
		isSystem: false,
		canRemove: true,
		lockReason: null,
		...overrides
	} satisfies AssignedRole;
}

/** Creates a role the user does not hold: assignable unless overridden. */
function makeAssignable(name: string, rank: number, overrides: Partial<AssignableRole> = {}) {
	return {
		id: `id-${name}`,
		name,
		rank,
		scope: 'Tenant',
		isSystem: false,
		canAssign: true,
		lockReason: null,
		missingPermissions: [],
		...overrides
	} satisfies AssignableRole;
}

const COMPLIANCE = makeAssigned('Compliance Reviewer', 120);
const HELD_USER = makeAssigned('User', 100, { isSystem: true });

/** State A of the artboard: a rank 200 caller who outranks a rank 120 user. */
function makeAssignment(overrides: Partial<UserRoleAssignment> = {}): UserRoleAssignment {
	return {
		relation: 'CallerOutranks',
		callerRank: 200,
		targetRank: 120,
		callerHighestRoles: [{ id: 'id-Admin', name: 'Admin' }],
		targetHighestRoles: [{ id: 'id-Compliance Reviewer', name: 'Compliance Reviewer' }],
		canManage: true,
		canAssignRoles: true,
		canManageTwoFactor: true,
		canViewAuditTrail: true,
		currentRoles: [COMPLIANCE, HELD_USER],
		assignableRoles: [
			makeAssignable('Superuser', 300, { isSystem: true, canAssign: false }),
			makeAssignable('Admin', 200, {
				isSystem: true,
				canAssign: false,
				lockReason: 'RankEqualsCaller'
			}),
			makeAssignable('Support', 150)
		],
		...overrides
	};
}

/** The same user seen by a caller who holds only users.view. */
const VIEW_ONLY = makeAssignment({
	canManage: false,
	canAssignRoles: false,
	canManageTwoFactor: false,
	currentRoles: [
		{ ...COMPLIANCE, canRemove: false, lockReason: 'AssignRolesNotHeld' },
		{ ...HELD_USER, canRemove: false, lockReason: 'AssignRolesNotHeld' }
	],
	assignableRoles: []
});

/**
 * The text of a server render, screen reader only text included: comments and tags stripped,
 * reading quoted attribute values whole since class values may contain `>`.
 */
function textOf(body: string): string {
	return body.replace(/<!--[\s\S]*?-->/g, '').replace(/<(?:[^>"']|"[^"]*"|'[^']*')*>/g, ' ');
}

describe('RankRelationBanner', () => {
	it('names both highest roles, and no rank, when the caller outranks the user', () => {
		const { body } = render(RankRelationBanner, {
			props: { assignment: makeAssignment() }
		});

		expect(body).toContain('role="note"');
		expect(body).toContain('You outrank this user');
		expect(body).toContain(
			'Your highest role, Admin, is above their highest role, Compliance Reviewer.'
		);
		expect(body).not.toContain('lack the permissions');
		// Ranks 200 and 120 are in the read model; no number reaches the page.
		expect(textOf(body)).not.toMatch(/\d/);
	});

	it('adds the no-permissions notice for an outranking caller without actions', () => {
		const { body } = render(RankRelationBanner, { props: { assignment: VIEW_ONLY } });

		expect(body).toContain('You outrank this user');
		expect(body).toContain(
			'You outrank this user but lack the permissions to change their roles or account.'
		);
	});

	it('shows the dashed locked notice for a user on the caller level', () => {
		const { body } = render(RankRelationBanner, {
			props: {
				assignment: makeAssignment({
					relation: 'SameRank',
					targetRank: 200,
					targetHighestRoles: [{ id: 'id-Admin', name: 'Admin' }]
				})
			}
		});

		expect(body).toContain('border-dashed');
		expect(body).toContain('You cannot manage this user');
		expect(body).toContain('Their highest role, Admin, is on your level.');
		expect(body).not.toContain('role="note"');
		expect(textOf(body)).not.toMatch(/\d/);
	});

	it('shows the locked notice for the caller own account', () => {
		const { body } = render(RankRelationBanner, {
			props: { assignment: makeAssignment({ relation: 'Self' }) }
		});

		expect(body).toContain('This is your own account.');
		expect(body).toContain('You cannot change your own roles');
		expect(body).not.toContain('You cannot manage this user');
	});

	it('names both sides for a user who outranks the caller, with no rank', () => {
		const { body } = render(RankRelationBanner, {
			props: {
				assignment: makeAssignment({
					relation: 'TargetOutranks',
					targetRank: 300,
					targetHighestRoles: [{ id: 'id-Superuser', name: 'Superuser' }]
				})
			}
		});

		expect(body).toContain('border-dashed');
		expect(body).toContain('Their highest role, Superuser, is above your highest role, Admin.');
		expect(textOf(body)).not.toMatch(/\d/);
	});

	it('names no caller role when the read model reports none (fail-closed scope)', () => {
		const { body } = render(RankRelationBanner, {
			props: {
				assignment: makeAssignment({
					relation: 'TargetOutranks',
					callerRank: 0,
					targetRank: 300,
					callerHighestRoles: [],
					targetHighestRoles: [{ id: 'id-Superuser', name: 'Superuser' }]
				})
			}
		});

		expect(body).toContain('You cannot manage this user');
		expect(body).toContain('This user is above your level.');
		expect(body).not.toContain('your highest role');
		expect(textOf(body)).not.toMatch(/\d/);
	});
});

describe('CurrentRoleRow', () => {
	it('gives a removable role a 44px Remove button named with the role', () => {
		const { body } = render(CurrentRoleRow, {
			props: {
				role: COMPLIANCE,
				removing: false,
				disabled: false,
				onremove: () => {}
			}
		});

		expect(body).toContain('aria-label="Remove Compliance Reviewer"');
		const button = tagWith(body, 'aria-label="Remove Compliance Reviewer"');
		expect(button).toContain('min-h-11 min-w-11');
		expect(body).toContain('Custom');
		// No rank chip, not even for screen readers: the rows are ordered by level instead.
		expect(textOf(body)).not.toMatch(/\d/);
		// The name wraps inside the row instead of pushing it wider than a phone screen.
		expect(body).toContain('min-w-0 flex-1');
	});

	it('shows the Locked pill with its reason and no button for a locked role', () => {
		const { body } = render(CurrentRoleRow, {
			props: {
				role: { ...HELD_USER, canRemove: false, lockReason: 'RankEqualsCaller' },
				removing: false,
				disabled: false,
				onremove: () => {}
			}
		});

		expect(body).not.toContain('<button');
		expect(body).toContain('Locked');
		expect(body).toContain('System');
		// The same pill and reason wording as a locked role on the roles page.
		expect(body).toContain('rounded-full');
		// The reason takes its own line, so it never squeezes the name on a phone.
		expect(body).toMatch(/<p class="basis-full[^"]*break-words[^"]*">Your level<\/p>/);
		expect(textOf(body)).toMatch(/Locked\s+Your level/);
	});

	it('shows only the Locked pill when the reason is unknown', () => {
		const { body } = render(CurrentRoleRow, {
			props: {
				role: { ...HELD_USER, canRemove: false, lockReason: null },
				removing: false,
				disabled: false,
				onremove: () => {}
			}
		});

		expect(body).toContain('Locked');
		expect(textOf(body)).not.toContain('Your level');
	});

	it.each(['AssignRolesNotHeld', 'SelfAssignment', 'TargetNotOutranked'] as const)(
		'shows only the Locked pill for the account-level reason %s, stated once outside the rows',
		(lockReason) => {
			const { body } = render(CurrentRoleRow, {
				props: {
					role: { ...HELD_USER, canRemove: false, lockReason },
					removing: false,
					disabled: false,
					onremove: () => {}
				}
			});

			expect(body).toContain('Locked');
			expect(body).not.toContain('basis-full');
		}
	);

	it('carries no "You" badge: the roles are the user\'s, not the caller\'s', () => {
		const { body } = render(CurrentRoleRow, {
			props: { role: COMPLIANCE, removing: false, disabled: false, onremove: () => {} }
		});

		expect(textOf(body)).not.toContain('You');
	});
});

describe('AssignRoleSelect', () => {
	it('links the ordering note to a 44px trigger and a full-width button on a narrow card', () => {
		const { body } = render(AssignRoleSelect, {
			props: {
				userId: 'target',
				roles: makeAssignment().assignableRoles,
				callerRank: 200,
				cooldown: createCooldown()
			}
		});

		expect(body).toContain('id="role-select-description"');
		expect(body).toContain('Highest level first. Roles this user already holds are not listed.');
		const trigger = tagWith(body, 'id="role-select"');
		expect(trigger).toContain('aria-describedby="role-select-description"');
		expect(trigger).toContain('min-h-11');
		expect(body).toContain('Select a role...');
		// The trigger and button share a row by the card's width, not the viewport's.
		expect(body).toContain('min-h-11 w-full @sm:w-auto');
	});

	it('says no role can be assigned when every option is locked', () => {
		const { body } = render(AssignRoleSelect, {
			props: {
				userId: 'target',
				roles: [makeAssignable('Admin', 200, { canAssign: false, lockReason: 'RankEqualsCaller' })],
				callerRank: 200,
				cooldown: createCooldown()
			}
		});

		expect(body).toContain('No roles you can assign');
		expect(body).not.toContain('Select a role...');
	});
});

describe('AssignRoleOptions', () => {
	/** The markup of the option whose `data-value` is `name`, up to the next option. */
	function optionOf(body: string, name: string): string {
		const start = body.lastIndexOf('<div', body.indexOf(`data-value="${name}"`));
		expect(start, name).toBeGreaterThan(-1);
		const next = body.indexOf('role="option"', body.indexOf(`data-value="${name}"`));
		return body.slice(start, next === -1 ? undefined : next);
	}

	const ROLES = [
		makeAssignable('Superuser', 300, {
			isSystem: true,
			canAssign: false,
			lockReason: 'RankAboveCaller'
		}),
		makeAssignable('Admin', 200, {
			isSystem: true,
			canAssign: false,
			lockReason: 'RankEqualsCaller'
		}),
		makeAssignable('Support', 150),
		makeAssignable('Billing', 120, {
			canAssign: false,
			lockReason: 'PermissionsNotHeld',
			missingPermissions: ['users.manage', 'roles.manage']
		}),
		makeAssignable('Auditor', 50, { canAssign: false, lockReason: 'EmailNotVerified' })
	];

	function renderOpen(roles: AssignableRole[] = ROLES, callerRank = 200): string {
		return render(OpenAssignRoleOptions, { props: { roles, callerRank } }).body;
	}

	it('marks an assignable option enabled with "Can assign"', () => {
		const support = optionOf(renderOpen(), 'Support');

		expect(support).not.toContain('data-disabled');
		expect(support).toContain('Can assign');
	});

	it('disables a locked option and shows its reason in full', () => {
		const body = renderOpen();

		const superuser = optionOf(body, 'Superuser');
		expect(superuser).toContain('data-disabled');
		expect(superuser).toContain('Above you');
		expect(optionOf(body, 'Admin')).toContain('Your level');
		expect(superuser).not.toContain('Can assign');

		const billing = optionOf(body, 'Billing');
		expect(billing).toContain('data-disabled');
		expect(billing).toContain('users.manage');
		expect(billing).toContain('which you do not hold');
		// The reason wraps rather than being cut off.
		expect(billing).not.toMatch(/\btruncate">Grants/);

		const auditor = optionOf(body, 'Auditor');
		expect(auditor).toContain('data-disabled');
		expect(auditor).toContain('verified email');
	});

	it('disables options from canAssign alone, not from rank', () => {
		const body = renderOpen([
			makeAssignable('Above', 300),
			makeAssignable('Below', 100, { canAssign: false, lockReason: 'AssignRolesNotHeld' })
		]);

		expect(optionOf(body, 'Above')).not.toContain('data-disabled');
		expect(optionOf(body, 'Below')).toContain('data-disabled');
	});

	it('shows no rank number on any option or on the divider', () => {
		// Ranks 300 to 50 are on the roles; their names and reasons carry no digits.
		const body = renderOpen();

		expect(textOf(body)).not.toMatch(/\d/);
	});

	it('puts the "Your level" divider after the roles at or above the caller and before the rest', () => {
		const body = renderOpen();
		const divider = body.indexOf('>Your level</span>');

		expect(divider).toBeGreaterThan(-1);
		expect(body.indexOf('data-value="Admin"')).toBeLessThan(divider);
		expect(body.indexOf('data-value="Superuser"')).toBeLessThan(divider);
		expect(body.indexOf('data-value="Support"')).toBeGreaterThan(divider);
		expect(body.indexOf('data-value="Auditor"')).toBeGreaterThan(divider);
	});

	it('names the group under the divider for screen readers as the roles below the caller', () => {
		const body = renderOpen();
		const heading = body.indexOf('<span class="sr-only">Below your level</span>');

		// The visible "Your level" pin is hidden from screen readers, so the group is not
		// announced as the caller's own level, which a RankEqualsCaller option also reads as.
		expect(body).toContain('aria-hidden="true">Your level</span>');
		expect(heading).toBeGreaterThan(body.indexOf('data-value="Admin"'));
		expect(heading).toBeLessThan(body.indexOf('data-value="Support"'));
	});

	it('renders no divider when no role ranks below the caller', () => {
		const body = renderOpen([makeAssignable('Superuser', 300, { canAssign: false })]);

		expect(body).toContain('data-value="Superuser"');
		expect(body).not.toContain('>Your level</span>');
	});
});

describe('RoleManagement', () => {
	it('lists the current roles and the assign list for a caller who can assign', () => {
		const { body } = render(RoleManagement, {
			props: { user: USER, assignment: makeAssignment(), cooldown: createCooldown() }
		});

		expect(body).toContain('aria-label="Remove Compliance Reviewer"');
		expect(body).toContain('aria-label="Remove User"');
		expect(body).toContain('id="role-select"');
		expect(body).not.toContain('requires the user to have a verified email');
	});

	it('notes the verified email rule when the user has not verified theirs', () => {
		const { body } = render(RoleManagement, {
			props: {
				user: { ...USER, emailConfirmed: false },
				assignment: makeAssignment(),
				cooldown: createCooldown()
			}
		});

		expect(body).toContain(
			'Assigning a role above No authority requires the user to have a verified email.'
		);
	});

	it('locks every role and hides the assign list for a users.view-only caller', () => {
		const { body } = render(RoleManagement, {
			props: { user: USER, assignment: VIEW_ONLY, cooldown: createCooldown() }
		});

		expect(body).not.toContain('aria-label="Remove');
		expect(body).not.toContain('id="role-select"');
		expect(body).toContain('Compliance Reviewer');
		expect(textOf(body)).toContain('Locked');
		// The banner's no-permissions notice explains it; no row or note repeats it.
		expect(body).not.toContain('Changing roles requires users.assign_roles');
	});

	it('offers the assign list from the server flag alone, whatever the session holds', () => {
		// A caller with users.assign_roles but without roles.view: the server still lists the
		// roles, with no missing permission names, and the page needs nothing else.
		const assignment = makeAssignment({
			canManage: false,
			assignableRoles: [
				makeAssignable('Auditor', 50, {
					canAssign: false,
					lockReason: 'PermissionsNotHeld',
					missingPermissions: []
				}),
				makeAssignable('Support', 150)
			]
		});
		const { body } = render(RoleManagement, {
			props: { user: USER, assignment, cooldown: createCooldown() }
		});

		expect(body).toContain('id="role-select"');
		expect(body).toContain('Select a role...');
	});

	it('says once why roles are locked when the caller outranks the user but cannot assign', () => {
		const assignment = makeAssignment({
			canAssignRoles: false,
			assignableRoles: [],
			currentRoles: [
				makeAssigned('Compliance Reviewer', 120, {
					canRemove: false,
					lockReason: 'AssignRolesNotHeld'
				}),
				{ ...HELD_USER, canRemove: false, lockReason: 'AssignRolesNotHeld' }
			]
		});
		const { body } = render(RoleManagement, {
			props: { user: USER, assignment, cooldown: createCooldown() }
		});

		expect(body).not.toContain('id="role-select"');
		expect(body.match(/Changing roles requires users\.assign_roles/g)).toHaveLength(1);
		expect(body).not.toContain('basis-full');
		// Stated before the rows, so the reason is read before a column of Locked pills.
		expect(body.indexOf('Changing roles requires')).toBeLessThan(
			body.indexOf('Compliance Reviewer')
		);
	});

	it('shows no lock reason when the caller can assign', () => {
		const { body } = render(RoleManagement, {
			props: { user: USER, assignment: makeAssignment(), cooldown: createCooldown() }
		});

		expect(body).not.toContain('Changing roles requires users.assign_roles');
	});

	it('lists the role names only, with no action, when the assignment failed to load', () => {
		const { body } = render(RoleManagement, {
			props: { user: USER, assignment: null, cooldown: createCooldown() }
		});

		expect(body).toContain('Compliance Reviewer');
		expect(body).not.toContain('<button');
		expect(body).not.toContain('id="role-select"');
	});
});

describe('UserManagementCard', () => {
	it('warns and locks the actions when the assignment failed to load', () => {
		const { body } = render(UserManagementCard, {
			props: { user: USER, assignment: null, cooldown: createCooldown() }
		});

		expect(body).toContain('Could not load what you can do with this user.');
		expect(body).not.toContain('You outrank this user');
		expect(body).not.toContain('Lock Account');
	});

	it('shows the account actions only when the server allows managing the user', () => {
		const managed = render(UserManagementCard, {
			props: {
				user: USER,
				assignment: makeAssignment(),
				cooldown: createCooldown()
			}
		});
		const viewOnly = render(UserManagementCard, {
			props: {
				user: USER,
				assignment: VIEW_ONLY,
				cooldown: createCooldown()
			}
		});

		expect(managed.body).toContain('Lock Account');
		expect(viewOnly.body).not.toContain('Lock Account');
		// The locked card is no longer dimmed: the banner explains it instead.
		expect(viewOnly.body).not.toContain('opacity-60');
	});
});

describe('UserDetailCards', () => {
	const CALLER = {
		id: 'caller',
		username: 'caller@example.com',
		email: 'caller@example.com',
		hasAvatar: false,
		roles: ['Admin'],
		permissions: ['users.view', 'users.view_pii'],
		emailConfirmed: true,
		twoFactorEnabled: false,
		linkedProviders: [],
		hasPassword: true
	};
	const TWO_FACTOR_USER: AdminUser = { ...USER, twoFactorEnabled: true };

	/** Renders the cards for a user with 2FA on, under the given role assignment. */
	function renderCards(assignment: UserRoleAssignment | null): string {
		return render(UserDetailCards, {
			props: { user: TWO_FACTOR_USER, assignment, currentUser: CALLER }
		}).body;
	}

	it('offers to disable 2FA only when the server allows it', () => {
		expect(renderCards(makeAssignment())).toContain('>Disable<');
		expect(renderCards(makeAssignment({ canManageTwoFactor: false }))).not.toContain('>Disable<');
	});

	it('names the caller highest role from the read model, not from the signed-in user roles', () => {
		const body = renderCards(
			makeAssignment({ callerHighestRoles: [{ id: 'id-Support', name: 'Support' }] })
		);

		expect(body).toContain(
			'Your highest role, Support, is above their highest role, Compliance Reviewer.'
		);
		expect(body).not.toContain('Your highest role, Admin');
	});

	it('offers no account action when the role assignment did not load', () => {
		const body = renderCards(null);

		expect(body).not.toContain('>Disable<');
		expect(body).not.toContain('Lock Account');
	});
});
