import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import type { AdminRole, CallerRoleAuthority } from '$lib/types';
import RoleLadder from './RoleLadder.svelte';
import RoleLadderItem from './RoleLadderItem.svelte';
import RoleAuthorityBanner from './RoleAuthorityBanner.svelte';
import RankRulesPanel from './RankRulesPanel.svelte';

// Server-rendered markup contracts for the roles page ladder. Layout and contrast were
// checked in a real browser; these guard the structure and the server-driven states.

/** Creates a role as the roles list returns it: a locked custom tenant role unless overridden. */
function makeRole(name: string, rank: number, overrides: Partial<AdminRole> = {}): AdminRole {
	return {
		id: `id-${name}`,
		name,
		rank,
		isSystem: false,
		scope: 'Tenant',
		userCount: 2,
		permissions: [],
		canManage: false,
		canEditDescription: false,
		heldByCaller: false,
		lockReason: 'RankAboveCaller',
		missingPermissions: [],
		...overrides
	};
}

const SUPERUSER = makeRole('Superuser', 300, {
	isSystem: true,
	scope: 'Platform',
	grantsAllPermissions: true
});
const ADMIN = makeRole('Admin', 200, {
	isSystem: true,
	heldByCaller: true,
	lockReason: 'RankEqualsCaller',
	permissions: ['users.view', 'roles.view']
});
const SUPPORT = makeRole('Support', 150, {
	canManage: true,
	canEditDescription: true,
	lockReason: null,
	permissions: ['users.view']
});
const USER = makeRole('User', 100, { isSystem: true, lockReason: 'RolesManageNotHeld' });
const ROLES = [SUPERUSER, ADMIN, SUPPORT, USER];

/** The seeded Admin: rank 200, without roles.manage. */
const VIEW_ONLY_ADMIN: CallerRoleAuthority = {
	rank: 200,
	highestRoles: [{ id: 'id-Admin', name: 'Admin' }],
	canManageRoles: false,
	newRoleRankRange: { min: 0, max: 199, limitedByCeiling: false },
	tenantRankCeiling: 300
};

/** The rail node of a held role at the caller rank ("Your rank"). */
const PIN_NODE = /<span class="[^"]*\bring-4\b[^"]*">\s*<svg[^>]*lucide-map-pin/;
/** The rail node of a role the caller can manage. */
const CAN_MANAGE_NODE =
	/<span class="[^"]*rounded-full bg-background text-success\b[^"]*">\s*<svg[^>]*lucide-circle-check/;

/** A custom role manager at rank 150 who also holds the built-in User role. */
const ROLE_MANAGER = makeRole('RoleManager', 150, {
	heldByCaller: true,
	lockReason: 'RankEqualsCaller'
});
const HELD_USER = makeRole('User', 100, {
	isSystem: true,
	heldByCaller: true,
	canManage: true,
	canEditDescription: true,
	lockReason: null
});
/** The ladder a RoleManager caller sees: Admin ranks above and is not held. */
const ROLE_MANAGER_ROLES = [
	SUPERUSER,
	makeRole('Admin', 200, { isSystem: true, permissions: ['users.view', 'roles.view'] }),
	ROLE_MANAGER,
	HELD_USER
];
const ROLE_MANAGER_AUTHORITY: CallerRoleAuthority = {
	rank: 150,
	highestRoles: [{ id: 'id-RoleManager', name: 'RoleManager' }],
	canManageRoles: true,
	newRoleRankRange: { min: 0, max: 149, limitedByCeiling: false },
	tenantRankCeiling: 300
};

/** Asserts that every needle occurs in the markup, each after the one before it. */
function expectInOrder(body: string, ...needles: string[]): void {
	let previous = -1;
	for (const needle of needles) {
		const index = body.indexOf(needle, previous + 1);
		expect(index, needle).toBeGreaterThan(previous);
		previous = index;
	}
}

describe('RoleLadderItem', () => {
	it('does not repeat Locked when the lock reason is unknown', () => {
		const role = makeRole('Legacy', 100, { lockReason: null });
		const { body } = render(RoleLadderItem, { props: { role } });

		expect(body).toContain('aria-label="View role Legacy, Locked"');
		expect(body.match(/Locked/g)).toHaveLength(2);
	});

	it('switches to two columns from the card width, not the viewport', () => {
		const { body } = render(RoleLadderItem, { props: { role: SUPPORT } });

		expect(body).toContain('@container');
		expect(body).toContain('@xl:grid-cols-[minmax(0,1fr)_auto]');
		expect(body).not.toMatch(/\bmd:/);
	});

	it('opens a manageable role through a 44px stretched link named with its status', () => {
		const { body } = render(RoleLadderItem, { props: { role: SUPPORT } });

		expect(body).toContain('href="/admin/roles/id-Support"');
		expect(body).toContain('aria-label="Open role Support, Can manage"');
		expect(body).toMatch(/<a[^>]*class="[^"]*\bmin-h-11\b/);
		expect(body).toMatch(/<a[^>]*class="[^"]*\bafter:absolute\b[^"]*\bafter:inset-0\b/);
		expect(body).not.toContain('border-dashed');
	});

	it('marks a locked role with a dashed card, the Locked pill and its reason', () => {
		const { body } = render(RoleLadderItem, { props: { role: SUPERUSER } });

		expect(body).toContain('aria-label="View role Superuser, Locked, Ranks above you"');
		expect(body).toContain('border-dashed');
		expect(body).toContain('Implicit full access');
		expect(body).toContain('Platform');
	});

	it('shows View only for a caller without roles.manage', () => {
		const { body } = render(RoleLadderItem, { props: { role: USER } });

		expect(body).toContain('View only');
		expect(body).toContain('Changing roles requires roles.manage');
	});

	it('badges a held role and summarizes its permissions by category', () => {
		const { body } = render(RoleLadderItem, { props: { role: ADMIN } });

		expect(body).toContain('You hold this role');
		expect(body).toContain('Same rank as you');
		expect(body).toMatch(/users<\/span>\s*<span[^>]*>view<\/span>/);
	});

	it('pins a held role at the caller rank on the rail', () => {
		const { body } = render(RoleLadderItem, { props: { role: ROLE_MANAGER, pinRank: 150 } });

		expect(body).toMatch(PIN_NODE);
		expect(body).toContain('You hold this role');
	});

	it('shows the status node, not the pin, for a held role below the caller rank', () => {
		const { body } = render(RoleLadderItem, { props: { role: HELD_USER, pinRank: 150 } });

		expect(body).not.toMatch(PIN_NODE);
		expect(body).toMatch(CAN_MANAGE_NODE);
		expect(body).toContain('You hold this role');
	});

	it('does not pin a held role without a pin rank', () => {
		const { body } = render(RoleLadderItem, { props: { role: ROLE_MANAGER } });

		expect(body).not.toMatch(PIN_NODE);
		expect(body).toContain('You hold this role');
	});

	it('prefixes the rank number with a screen reader label', () => {
		const { body } = render(RoleLadderItem, { props: { role: SUPPORT } });

		expect(body).toMatch(/<span class="sr-only">Rank<\/span>\s*150/);
	});
});

describe('RoleLadder', () => {
	it('places the marker below the caller rank roles and the rank 0 slot last', () => {
		const { body } = render(RoleLadder, { props: { roles: ROLES, authority: VIEW_ONLY_ADMIN } });

		expectInOrder(
			body,
			'aria-label="Platform scope roles, highest rank first"',
			'Platform and tenant boundary',
			'id-Admin',
			'role="note"',
			'id-Support',
			'id-User',
			'Rank 0 - where new custom roles start.'
		);
	});

	it('uses the view-only marker copy for a caller without roles.manage', () => {
		const { body } = render(RoleLadder, { props: { roles: ROLES, authority: VIEW_ONLY_ADMIN } });

		expect(body).toContain('You are here - rank 200');
		expect(body).toContain('Changing them requires the roles.manage permission.');
	});

	it('states the custom rank range from the tenant rank ceiling', () => {
		const { body } = render(RoleLadder, { props: { roles: ROLES, authority: VIEW_ONLY_ADMIN } });

		expect(body).toContain('Custom roles rank 0 to 299.');
	});

	it('renders the ladder without a marker when the authority did not load', () => {
		const { body } = render(RoleLadder, { props: { roles: ROLES, authority: null } });

		expect(body).toContain('id-Support');
		expect(body).not.toContain('role="note"');
		expect(body).toContain('Built-in tenant roles and every custom role.');
	});

	it('pins only the held roles at the caller rank', () => {
		const { body } = render(RoleLadder, {
			props: { roles: ROLE_MANAGER_ROLES, authority: ROLE_MANAGER_AUTHORITY }
		});

		expect(body.match(new RegExp(PIN_NODE, 'g'))).toHaveLength(1);
		// The rail node renders before the card, so the pin sits between Admin and RoleManager.
		expectInOrder(
			body,
			'id-Admin',
			'ring-4',
			'id-RoleManager',
			'You are here - rank 150',
			'id-User'
		);
		expect(body.match(/You hold this role/g)).toHaveLength(2);
	});

	it('pins a held platform role at the caller rank in the platform section', () => {
		const heldSuperuser = makeRole('Superuser', 300, {
			isSystem: true,
			scope: 'Platform',
			heldByCaller: true,
			lockReason: 'RankEqualsCaller'
		});
		const { body } = render(RoleLadder, {
			props: {
				roles: [heldSuperuser, ADMIN, SUPPORT, USER],
				authority: { ...VIEW_ONLY_ADMIN, rank: 300 }
			}
		});

		expect(body.match(new RegExp(PIN_NODE, 'g'))).toHaveLength(1);
		expectInOrder(body, 'ring-4', 'id-Superuser', 'Platform and tenant boundary');
	});

	it('pins only the highest held role when the authority did not load', () => {
		const { body } = render(RoleLadder, {
			props: { roles: ROLE_MANAGER_ROLES, authority: null }
		});

		expect(body.match(new RegExp(PIN_NODE, 'g'))).toHaveLength(1);
		expectInOrder(body, 'id-Admin', 'ring-4', 'id-RoleManager', 'id-User');
		expect(body.match(/You hold this role/g)).toHaveLength(2);
	});

	it('leaves out the platform section and boundary without platform roles', () => {
		const { body } = render(RoleLadder, {
			props: { roles: [ADMIN, SUPPORT], authority: VIEW_ONLY_ADMIN }
		});

		expect(body).not.toContain('Platform scope roles');
		expect(body).not.toContain('Platform and tenant boundary');
		expect(body).toContain('Tenant scope roles, highest rank first');
	});

	it('shows the empty state without roles', () => {
		const { body } = render(RoleLadder, { props: { roles: [], authority: VIEW_ONLY_ADMIN } });

		expect(body).toContain('No roles found.');
		expect(body).not.toContain('<ol');
	});
});

describe('RoleAuthorityBanner', () => {
	it('tells a view-only caller why and hides the Can manage legend', () => {
		const { body } = render(RoleAuthorityBanner, {
			props: { authority: VIEW_ONLY_ADMIN, roles: ROLES }
		});

		expect(body).toContain('You are signed in as Admin, rank 200');
		expect(body).toContain('You can view roles but not change them');
		expect(body).not.toContain('Can manage');
		expect(body).toMatch(/<li[^>]*>.*?lucide-eye.*?View only/s);
	});

	it('counts the manageable roles for a caller who can manage roles', () => {
		const { body } = render(RoleAuthorityBanner, {
			props: { authority: { ...VIEW_ONLY_ADMIN, canManageRoles: true }, roles: ROLES }
		});

		expect(body).toContain('You can manage 1 of the 2 roles below.');
		expect(body).toContain('Can manage');
		expect(body).not.toContain('View only');
	});

	it('leaves out the manage count when no role ranks below the caller', () => {
		const { body } = render(RoleAuthorityBanner, {
			props: {
				authority: { ...VIEW_ONLY_ADMIN, rank: 0, highestRoles: [], canManageRoles: true },
				roles: ROLES
			}
		});

		expect(body).toContain('You hold no roles, rank 0');
		expect(body).not.toContain('You can manage');
		expect(body).not.toContain('of the 0');
	});

	it('joins tied highest roles and covers a caller without roles', () => {
		const tied = render(RoleAuthorityBanner, {
			props: {
				authority: {
					...VIEW_ONLY_ADMIN,
					highestRoles: [
						{ id: 'a', name: 'Admin' },
						{ id: 'b', name: 'Auditor' }
					]
				},
				roles: ROLES
			}
		});
		expect(tied.body).toContain('You are signed in as Admin and Auditor, rank 200');

		const none = render(RoleAuthorityBanner, {
			props: { authority: { ...VIEW_ONLY_ADMIN, rank: 0, highestRoles: [] }, roles: ROLES }
		});
		expect(none.body).toContain('You hold no roles, rank 0');
	});
});

describe('RankRulesPanel', () => {
	it('states the ceiling and the built-in ranks from the server data', () => {
		const { body } = render(RankRulesPanel, { props: { roles: ROLES, tenantRankCeiling: 300 } });

		expect(body).toContain('Custom roles can be ranked 0 to 299');
		expect(body).toContain('Built-in roles: User 100, Admin 200, Superuser 300.');
	});

	it('drops the ceiling clause when there is none', () => {
		const { body } = render(RankRulesPanel, { props: { roles: ROLES, tenantRankCeiling: null } });

		expect(body).toContain('Custom roles can never be ranked at or above your own rank.');
	});
});
