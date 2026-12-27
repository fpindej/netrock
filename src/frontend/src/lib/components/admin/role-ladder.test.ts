import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import * as m from '#lib/paraglide/messages';
import { textOf } from '../../../test-utils';
import type { AdminRole, CallerRoleAuthority, RolePlacementOption } from '#lib/types';
import RoleLadder from './RoleLadder.svelte';
import RoleLadderItem from './RoleLadderItem.svelte';
import RoleAuthorityBanner from './RoleAuthorityBanner.svelte';
import RankRulesPanel from './RankRulesPanel.svelte';
import RolePlacementPicker from './RolePlacementPicker.svelte';
import RoleLadderSection from './RoleLadderSection.svelte';
import NoAuthorityLevel from './NoAuthorityLevel.svelte';
import { NO_ROLE_DROP_TARGETS } from '#lib/utils';
import type { RoleLadderDrag } from './role-drag';

// Server-rendered markup contracts for the roles page ladder and the Move dialog body: they guard
// the structure and the server-driven states.

/** Creates a role as the roles list returns it: a locked custom platform role unless overridden. */
function makeRole(name: string, rank: number, overrides: Partial<AdminRole> = {}): AdminRole {
	return {
		id: `id-${name}`,
		name,
		rank,
		isSystem: false,
		scope: 'Platform',
		userCount: 2,
		permissions: [],
		grantsAllPermissions: false,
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
	permissions: ['platform.users.view', 'platform.roles.view']
});
const SUPPORT = makeRole('Support', 150, {
	canManage: true,
	canEditDescription: true,
	lockReason: null,
	permissions: ['platform.users.view']
});
const USER = makeRole('User', 100, { isSystem: true, lockReason: 'RolesManageNotHeld' });
const ROLES = [SUPERUSER, ADMIN, SUPPORT, USER];

/** An example Admin: rank 200, without platform.roles.manage. */
const VIEW_ONLY_ADMIN: CallerRoleAuthority = {
	rank: 200,
	highestRoles: [{ id: 'id-Admin', name: 'Admin' }],
	canManageRoles: false,
	tenantRankCeiling: 300
};

/** The rail node of the caller's level ("You"). */
const PIN_NODE = /<span class="[^"]*\bring-4\b[^"]*">\s*<svg[^>]*lucide-map-pin/;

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
	makeRole('Admin', 200, {
		isSystem: true,
		permissions: ['platform.users.view', 'platform.roles.view']
	}),
	ROLE_MANAGER,
	HELD_USER
];
const ROLE_MANAGER_AUTHORITY: CallerRoleAuthority = {
	rank: 150,
	highestRoles: [{ id: 'id-RoleManager', name: 'RoleManager' }],
	canManageRoles: true,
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

	it('fills its grid cell and pins the actions to the bottom, narrow or wide', () => {
		const { body } = render(RoleLadderItem, { props: { role: SUPPORT, onMove: () => {} } });

		expect(body).toContain('<div class="@container h-full">');
		expect(body).toMatch(/class="relative flex h-full flex-col [^"]*@xl:grid @xl:grid-cols-/);
		expect(body).toContain('@xl:grid-rows-[auto_1fr_auto]');
		expect(body).toMatch(/<div class="mt-auto [^"]*@xl:row-start-3[^"]*">\s*<span[^>]*>\s*<svg/);
		expectInOrder(body, 'class="mt-auto ', 'aria-label="Move role Support"', 'Open role');
	});

	it('opens a manageable role through a 44px stretched link named with its status', () => {
		const { body } = render(RoleLadderItem, { props: { role: SUPPORT } });

		expect(body).toContain('href="/admin/roles/id-Support"');
		expect(body).toContain('aria-label="Open role Support, Can change"');
		expect(body).toMatch(/<a[^>]*class="[^"]*\bmin-h-11\b/);
		expect(body).toMatch(/<a[^>]*class="[^"]*\bafter:absolute\b[^"]*\bafter:inset-0\b/);
		expect(body).not.toContain('border-dashed');
	});

	it('marks a locked role with a dashed card, the Locked pill and its reason', () => {
		const { body } = render(RoleLadderItem, { props: { role: SUPERUSER } });

		expect(body).toContain('aria-label="View role Superuser, Locked, Above you"');
		expect(body).toContain('border-dashed');
		expect(body).toContain('All platform permissions');
		expect(body).toContain('Platform');
	});

	it('shows View only for a caller without platform.roles.manage', () => {
		const { body } = render(RoleLadderItem, { props: { role: USER } });

		expect(body).toContain('View only');
		expect(body).toContain('Changing roles requires platform.roles.manage');
	});

	it('badges a held role and summarizes its permissions by category', () => {
		const { body } = render(RoleLadderItem, { props: { role: ADMIN } });

		expect(body).toContain('You hold this role');
		expect(body).toContain('Your level');
		expect(body).toMatch(/users<\/span>\s*<span[^>]*>view<\/span>/);
	});

	it('badges a held role on the caller level as You', () => {
		const { body } = render(RoleLadderItem, { props: { role: ROLE_MANAGER, pinRank: 150 } });

		expect(body).toMatch(
			/lucide-map-pin[\s\S]*?You<span class="sr-only">: You hold this role<\/span>/
		);
	});

	it('keeps You hold this role on a held role below the caller level', () => {
		const { body } = render(RoleLadderItem, { props: { role: HELD_USER, pinRank: 150 } });

		expect(body).toContain('You hold this role');
		expect(body).not.toContain('sr-only">: You hold');
	});

	it('keeps built-in roles fixed without advertising a level that others can join', () => {
		const { body } = render(RoleLadderItem, { props: { role: HELD_USER, onMove: () => {} } });
		expect(body).not.toContain('roles can join it');
		expect(body).not.toContain('Move role');
	});

	it('shows a 44px Move button above the stretched link on a movable role', () => {
		const { body } = render(RoleLadderItem, { props: { role: SUPPORT, onMove: () => {} } });

		expect(body).toMatch(
			/<button[^>]*class="[^"]*\brelative\b[^"]*\bz-10\b[^"]*\bmin-h-11\b[^"]*"[^>]*aria-label="Move role Support"/
		);
		// A sibling of the link, never inside it.
		expect(body.indexOf('Move role Support')).toBeLessThan(body.indexOf('<a '));
		expect(body).not.toMatch(/<a[^>]*>[^]*?<button[^]*?<\/a>/);
	});

	it('shows no Move button on a role the caller cannot move or without a handler', () => {
		const onMove = () => {};
		expect(render(RoleLadderItem, { props: { role: HELD_USER, onMove } }).body).not.toContain(
			'Move role'
		);
		expect(render(RoleLadderItem, { props: { role: ADMIN, onMove } }).body).not.toContain(
			'Move role'
		);
		expect(render(RoleLadderItem, { props: { role: SUPPORT } }).body).not.toContain('Move role');
	});
});

describe('RoleLadder', () => {
	it('places the marker after the caller level and No authority last', () => {
		const { body } = render(RoleLadder, { props: { roles: ROLES, authority: VIEW_ONLY_ADMIN } });

		expectInOrder(
			body,
			'aria-label="Platform scope roles, highest level first"',
			'id-Superuser',
			'id-Admin',
			'role="note"',
			'id-Support',
			'id-User',
			'No authority',
			'Where new roles start',
			'Roles here grant permissions but outrank no one.'
		);
	});

	it('shows no rank number anywhere', () => {
		const roles = [
			makeRole('Superuser', 307, { isSystem: true, scope: 'Platform' }),
			makeRole('Admin', 211, {
				isSystem: true,
				heldByCaller: true,
				lockReason: 'RankEqualsCaller'
			}),
			makeRole('Support', 137, { canManage: true, lockReason: null }),
			makeRole('Draft', 0, { canManage: true, lockReason: null })
		];
		const authority = { ...VIEW_ONLY_ADMIN, rank: 211, canManageRoles: true };
		const ladder = render(RoleLadder, { props: { roles, authority, onMove: () => {} } }).body;
		const banner = render(RoleAuthorityBanner, { props: { authority, roles } }).body;
		const rules = render(RankRulesPanel, { props: {} }).body;

		for (const body of [ladder, banner, rules]) {
			const text = textOf(body);
			expect(text).not.toMatch(/\b(307|211|137)\b/);
			expect(text).not.toMatch(/\brank\b/i);
		}
	});

	it('uses the view-only marker copy for a caller without platform.roles.manage', () => {
		const { body } = render(RoleLadder, { props: { roles: ROLES, authority: VIEW_ONLY_ADMIN } });

		expect(body).toContain('You are here.');
		expect(body).toContain('Changing them requires the platform.roles.manage permission.');
	});

	it('renders the ladder without a marker when the authority did not load', () => {
		const { body } = render(RoleLadder, { props: { roles: ROLES, authority: null } });

		expect(body).toContain('id-Support');
		expect(body).not.toContain('role="note"');
		expect(body).toContain(m.admin_roles_platformScopeHint());
	});

	it('groups tied roles into one dashed level with the same-level note', () => {
		const helpdesk = makeRole('Helpdesk', 150, { canManage: true, lockReason: null });
		const { body } = render(RoleLadder, {
			props: { roles: [ADMIN, helpdesk, SUPPORT, USER], authority: VIEW_ONLY_ADMIN }
		});

		expect(body.match(/Same level: neither role outranks the other\./g)).toHaveLength(1);
		expectInOrder(body, 'id-Helpdesk', 'id-Support', 'Same level: neither role outranks');
		// One rail node per level: the pin on the held Admin level, then a dot for the tie and User.
		expect(body.match(new RegExp(PIN_NODE, 'g'))).toHaveLength(1);
		expect(body.match(/size-2\.5 rounded-full/g)).toHaveLength(2);
	});

	it('keeps a whole tie at the caller level above the marker', () => {
		const auditor = makeRole('Auditor', 200, { lockReason: 'RankEqualsCaller' });
		const { body } = render(RoleLadder, {
			props: { roles: [ADMIN, auditor, SUPPORT], authority: VIEW_ONLY_ADMIN }
		});

		expectInOrder(body, 'id-Admin', 'id-Auditor', 'role="note"', 'id-Support');
	});

	it('always shows No authority, even empty, and lists the rank 0 roles in it', () => {
		const empty = render(RoleLadder, {
			props: { roles: [ADMIN, SUPPORT], authority: VIEW_ONLY_ADMIN }
		}).body;
		expect(empty).toContain('Where new roles start');
		expect(empty).not.toContain('aria-label="No authority"');

		const draft = makeRole('Draft', 0, { canManage: true, lockReason: null });
		const filled = render(RoleLadder, {
			props: { roles: [ADMIN, SUPPORT, draft], authority: VIEW_ONLY_ADMIN }
		}).body;
		expectInOrder(filled, 'Where new roles start', 'aria-label="No authority"', 'id-Draft');
	});

	it('puts the marker after No authority for a caller without authority', () => {
		const { body } = render(RoleLadder, {
			props: {
				roles: ROLES,
				authority: { ...VIEW_ONLY_ADMIN, rank: 0, highestRoles: [] }
			}
		});

		expectInOrder(body, 'Where new roles start', 'role="note"');
		expect(body).toContain('You are on the No authority level, so every role is locked to you.');
	});

	it('pins only the caller level', () => {
		const { body } = render(RoleLadder, {
			props: { roles: ROLE_MANAGER_ROLES, authority: ROLE_MANAGER_AUTHORITY }
		});

		expect(body.match(new RegExp(PIN_NODE, 'g'))).toHaveLength(1);
		// The rail node renders before the card, so the pin sits between Admin and RoleManager.
		expectInOrder(body, 'id-Admin', 'ring-4', 'id-RoleManager', 'You are here.', 'id-User');
		expect(body.match(/You hold this role/g)).toHaveLength(2);
	});

	it('pins a held platform role at the caller level in the platform section', () => {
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
		expectInOrder(body, 'ring-4', 'id-Superuser', 'role="note"', 'id-Admin');
	});

	it('pins only the highest held level when the authority did not load', () => {
		const { body } = render(RoleLadder, {
			props: { roles: ROLE_MANAGER_ROLES, authority: null }
		});

		expect(body.match(new RegExp(PIN_NODE, 'g'))).toHaveLength(1);
		expectInOrder(body, 'id-Admin', 'ring-4', 'id-RoleManager', 'id-User');
	});

	it('offers Move only on custom roles the caller can manage', () => {
		const { body } = render(RoleLadder, {
			props: { roles: [...ROLES, HELD_USER], authority: VIEW_ONLY_ADMIN, onMove: () => {} }
		});

		expect(body.match(/aria-label="Move role /g)).toHaveLength(1);
		expect(body).toContain('aria-label="Move role Support"');
	});

	it('omits historical roles from the ladder and its move controls', () => {
		const legacy = makeRole('Legacy', 100, { scope: 'Tenant', canManage: true });
		const { body } = render(RoleLadder, {
			props: { roles: [ADMIN, legacy, SUPPORT], authority: VIEW_ONLY_ADMIN, onMove: () => {} }
		});

		expect(body).not.toContain('Legacy');
		expect(body).not.toContain('Tenant scope');
		expect(body).toContain('Move role Support');
		expect(render(RoleLadder, { props: { roles: [legacy], authority: null } }).body).toContain(
			'No roles found.'
		);
	});

	it('shows the empty state without roles', () => {
		const { body } = render(RoleLadder, { props: { roles: [], authority: VIEW_ONLY_ADMIN } });

		expect(body).toContain('No roles found.');
		expect(body).not.toContain('<ol');
	});
});

describe('RoleAuthorityBanner', () => {
	it('tells a view-only caller why and hides the Can change legend', () => {
		const { body } = render(RoleAuthorityBanner, {
			props: { authority: VIEW_ONLY_ADMIN, roles: ROLES }
		});

		expect(body).toContain('You are signed in as Admin');
		expect(body).toContain('You can view roles but not change them');
		expect(body).not.toContain('Can change');
		expect(body).toMatch(/<li[^>]*>.*?lucide-eye.*?View only/s);
		expect(body).toContain('Your level');
	});

	it('counts the roles the server lets the caller change', () => {
		const { body } = render(RoleAuthorityBanner, {
			props: { authority: { ...VIEW_ONLY_ADMIN, canManageRoles: true }, roles: ROLES }
		});

		expect(body).toContain('You can change 1 role below your level.');
		expect(body).toContain('Can change');
		expect(body).not.toContain('View only');
	});

	it('says roles can be dragged only when the ladder offers it', () => {
		const authority = { ...VIEW_ONLY_ADMIN, canManageRoles: true };
		const offered = render(RoleAuthorityBanner, {
			props: { authority, roles: ROLES, offersDrag: true }
		}).body;
		const plain = render(RoleAuthorityBanner, { props: { authority, roles: ROLES } }).body;
		const viewOnly = render(RoleAuthorityBanner, {
			props: { authority: VIEW_ONLY_ADMIN, roles: ROLES, offersDrag: true }
		}).body;

		expect(offered).toContain('You can change 1 role below your level. Drag a role, or use Move.');
		expect(plain).not.toContain('Drag a role');
		expect(viewOnly).not.toContain('Drag a role');
	});

	it('leaves out the count when the caller can change no role', () => {
		const { body } = render(RoleAuthorityBanner, {
			props: {
				authority: { ...VIEW_ONLY_ADMIN, rank: 0, highestRoles: [], canManageRoles: true },
				roles: [ADMIN, USER]
			}
		});

		expect(body).toContain('You hold no roles');
		expect(body).not.toContain('You can change');
	});

	it('joins tied highest roles', () => {
		const { body } = render(RoleAuthorityBanner, {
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
		expect(body).toContain('You are signed in as Admin and Auditor');
	});
});

describe('RankRulesPanel', () => {
	it('explains levels without numbers', () => {
		const { body } = render(RankRulesPanel, { props: {} });

		expect(body).toContain('How levels work');
		expect(body).toContain("A user's level is the level of their highest role.");
		expect(body).toContain('Roles on the same level cannot manage each other');
		expect(body).toContain('New roles start in No authority.');
		expect(body).toContain(m.admin_roles_rulePlatform());
		expect(textOf(body)).not.toMatch(/\d/);
	});
});

const PICKER_ROLES = [
	makeRole('Admin', 200, { isSystem: true }),
	makeRole('RoleManager', 150),
	makeRole('Helpdesk', 120),
	makeRole('Support', 120),
	makeRole('Auditor', 110),
	makeRole('User', 100, { isSystem: true })
];
const AUDITOR = { id: 'id-Auditor', name: 'Auditor' };

/** A place relative to a role of `PICKER_ROLES`: open unless locked. */
function place(
	placement: RolePlacementOption['placement'],
	anchor: string | null,
	overrides: Partial<RolePlacementOption> = {}
): RolePlacementOption {
	return {
		anchorRoleId: anchor ? `id-${anchor}` : null,
		anchorRoleName: anchor,
		placement,
		canPlace: !overrides.lockReason,
		lockReason: null,
		isCurrent: false,
		respacedRoleCount: 0,
		...overrides
	};
}

const PICKER_OPTIONS = [
	place('Above', 'Admin', { lockReason: 'AtOrAboveCallerRank' }),
	place('SameAs', 'Admin', { lockReason: 'AtOrAboveCallerRank' }),
	place('SameAs', 'RoleManager', { lockReason: 'AtOrAboveCallerRank' }),
	place('Below', 'RoleManager', { lockReason: 'HoldersNotVerified' }),
	place('SameAs', 'Helpdesk'),
	place('SameAs', null, { isCurrent: true, lockReason: 'CurrentPosition' }),
	place('SameAs', 'User', { lockReason: 'Quarantined' as RolePlacementOption['lockReason'] }),
	place('Below', 'User', { respacedRoleCount: 2 }),
	place('NoAuthority', null)
];

describe('RolePlacementPicker', () => {
	const props = { role: AUDITOR, roles: PICKER_ROLES, options: PICKER_OPTIONS };

	/** Renders the picker with the default props, overridden by `extra`. */
	function picker(extra: { options?: RolePlacementOption[]; value?: string } = {}): string {
		return render(RolePlacementPicker, { props: { ...props, ...extra } }).body;
	}

	it('lists the places as a labelled radio group, with levels and gaps in words', () => {
		const body = picker();

		expect(body).toMatch(
			/role="radiogroup"[^>]*aria-label="Places for Auditor"|aria-label="Places for Auditor"[^>]*role="radiogroup"/
		);
		expectInOrder(
			body,
			'Admin, RoleManager',
			'Your level or above',
			'New level here',
			'Join Helpdesk and Support',
			'Its own level',
			'Join User',
			'New level here',
			'Join No authority'
		);
		expect(body.match(/role="radio"/g)).toHaveLength(6);
		expect(body).not.toMatch(/\b(200|150|120|110|100)\b/);
	});

	it('disables locked places and ties each one to its translated reason', () => {
		const body = picker();

		expect(body).toMatch(
			/<button[^>]*aria-describedby="([^"]+)-reason"[^>]*disabled[^>]*>|<button[^>]*disabled[^>]*aria-describedby="([^"]+)-reason"/
		);
		expect(body).toContain('Needs every user with this role to verify their email');
		// An unknown reason reads as Locked.
		expect(body).toMatch(/-reason"[^>]*>Locked<\/span>/);
		expect(body.match(/data-disabled/g)?.length).toBeGreaterThanOrEqual(3);
	});

	it('marks the current place and does not let it be chosen', () => {
		const body = picker();

		expectInOrder(body, 'Its own level', '(current)');
		expect(body.match(/\(current\)/g)).toHaveLength(1);
	});

	it('makes every place a 44px label wrapping its radio, and names gaps for screen readers', () => {
		const body = picker();

		expect(
			body.match(
				/<label[^>]*class="[^"]*\bmin-h-11\b[^"]*"[^>]*>\s*(<!--[^>]*-->)*\s*<button[^>]*role="radio"/g
			)
		).toHaveLength(6);
		expect(body).toContain('<span class="sr-only">below RoleManager</span>');
		expect(body).toContain('<span class="sr-only">below User</span>');
	});

	it('warns about unverified holders when a place is locked for them', () => {
		expect(picker()).toContain(
			'Moving it up needs every user with this role to have a verified email address.'
		);
		expect(picker({ options: PICKER_OPTIONS.slice(4) })).not.toContain('verified email');
	});

	it('previews the chosen place in words, with the respacing note', () => {
		const body = picker({ value: '7' });

		expect(body.match(/data-state="checked"/g)).toHaveLength(1);
		expect(body.match(/aria-checked="true"/g)).toHaveLength(1);
		expect(body).toContain('After the move');
		expect(body).toContain('Auditor sits below User and above No authority.');
		expect(body).toContain('2 other roles shift to make room; the order of roles does not change.');
	});

	it('asks for a choice before previewing, and never previews a locked place', () => {
		expect(picker()).toContain('Choose a place to see what changes.');
		expect(picker({ value: '3' })).toContain('Choose a place to see what changes.');
	});

	it('scrolls inside the list, so the dialog fits the viewport', () => {
		const group = picker().match(/<div[^>]*role="radiogroup"[^>]*>/)?.[0] ?? '';

		expect(group).toMatch(/class="[^"]*\boverflow-y-auto\b/);
		expect(group).toMatch(/class="[^"]*\bmd:min-h-0\b/);
	});
});

describe('drag and drop on the ladder', () => {
	/** A drag as the ladder passes it to its rows on a mouse. */
	function ladderDrag(overrides: Partial<RoleLadderDrag> = {}): RoleLadderDrag {
		return {
			begin: () => {},
			saving: false,
			disabled: false,
			waitSeconds: 0,
			targets: NO_ROLE_DROP_TARGETS,
			hovered: null,
			...overrides
		};
	}

	/** The drag handle of a card. */
	const HANDLE = /<span[^>]*title="Drag to a new place, or use Move"[^>]*>/;

	it('renders no drag handle in the server markup, and an always-present live region', () => {
		const { body } = render(RoleLadder, {
			props: { roles: ROLES, authority: VIEW_ONLY_ADMIN, onMove: () => {} }
		});

		expect(body).not.toMatch(HANDLE);
		expect(body).not.toContain('data-role-drop');
		expect(body).toMatch(/<p class="sr-only" role="status" aria-live="polite">/);
	});

	it('gives a role with Move a handle that is hidden from assistive technology and unfocusable', () => {
		const { body } = render(RoleLadderItem, {
			props: { role: SUPPORT, onMove: () => {}, drag: ladderDrag() }
		});

		const handle = body.match(HANDLE)?.[0] ?? '';
		expect(handle).toContain('aria-hidden="true"');
		expect(handle).not.toContain('tabindex');
		expect(handle).toMatch(/class="[^"]*\brelative\b[^"]*\bz-10\b[^"]*\bh-11\b/);
		expect(handle).not.toContain('touch-');
		expect(body.indexOf('Drag to a new place')).toBeLessThan(body.indexOf('Support'));
	});

	it('gives no handle to a role without Move', () => {
		const drag = ladderDrag();
		const onMove = () => {};

		expect(render(RoleLadderItem, { props: { role: ADMIN, onMove, drag } }).body).not.toMatch(
			HANDLE
		);
		expect(render(RoleLadderItem, { props: { role: HELD_USER, onMove, drag } }).body).not.toMatch(
			HANDLE
		);
		expect(render(RoleLadderItem, { props: { role: SUPPORT, drag } }).body).not.toMatch(HANDLE);
	});

	it('dims the dragged card and marks it busy while the move saves', () => {
		const dragging = render(RoleLadderItem, {
			props: { role: SUPPORT, onMove: () => {}, drag: ladderDrag({ draggedRoleId: SUPPORT.id }) }
		}).body;
		const saving = render(RoleLadderItem, {
			props: {
				role: SUPPORT,
				onMove: () => {},
				drag: ladderDrag({ draggedRoleId: SUPPORT.id, saving: true })
			}
		}).body;
		const other = render(RoleLadderItem, {
			props: { role: SUPPORT, onMove: () => {}, drag: ladderDrag({ draggedRoleId: 'id-Other' }) }
		}).body;

		expect(dragging).toContain('opacity-40');
		expect(dragging).not.toContain('aria-busy');
		expect(saving).toContain('aria-busy="true"');
		expect(other).not.toContain('opacity-40');
		// Only the content is dimmed, never a whole element around the handle, so the saving
		// spinner shows at full opacity.
		expect(saving).not.toMatch(/class="(?:[^"]*\s)?opacity-40[\s"]/);
		expect(saving).toContain('[&amp;>:not([data-drag-handle])]:opacity-40');
		expect(saving.match(HANDLE)?.[0]).toContain('data-drag-handle');
	});

	it('shows a spinner on the handle of the card whose move saves', () => {
		const saving = render(RoleLadderItem, {
			props: {
				role: SUPPORT,
				onMove: () => {},
				drag: ladderDrag({ draggedRoleId: SUPPORT.id, saving: true, disabled: true })
			}
		}).body;
		const dragging = render(RoleLadderItem, {
			props: {
				role: SUPPORT,
				onMove: () => {},
				drag: ladderDrag({ draggedRoleId: SUPPORT.id, disabled: true })
			}
		}).body;

		expect(saving.match(HANDLE)?.[0]).toBeDefined();
		expect(saving).toMatch(/lucide-loader-circle[^"]*motion-safe:animate-spin/);
		expect(dragging).not.toContain('animate-spin');
	});

	it('stops inviting a drag while one runs or a rate limit is waited out', () => {
		const handleOf = (drag: RoleLadderDrag) =>
			render(RoleLadderItem, { props: { role: SUPPORT, onMove: () => {}, drag } }).body.match(
				/<span[^>]*aria-hidden="true"[^>]*title="[^"]*"[^>]*>/
			)?.[0] ?? '';

		const open = handleOf(ladderDrag());
		const busy = handleOf(ladderDrag({ disabled: true }));
		const waiting = handleOf(ladderDrag({ disabled: true, waitSeconds: 12 }));

		expect(open).toContain('cursor-grab');
		expect(open).toContain('hover:bg-muted');
		expect(busy).toContain('cursor-default');
		expect(busy).not.toContain('cursor-grab');
		expect(busy).not.toContain('hover:bg-muted');
		expect(waiting).toContain('title="Wait 12s"');
	});

	it('shows the gaps below the marker and the levels to join, only where the targets say', () => {
		const drag = ladderDrag({
			targets: {
				gaps: new Map([
					[1, { index: 0 }],
					[3, { index: 1 }]
				]),
				levels: new Map([[2, { index: 2 }]])
			},
			hovered: 2
		});
		const { body } = render(RoleLadderSection, {
			props: {
				title: 'Platform',
				hint: 'Hint',
				listLabel: 'Platform roles',
				levels: [[ADMIN], [SUPPORT], [USER]],
				markerAuthority: VIEW_ONLY_ADMIN,
				markerIndex: 1,
				drag
			}
		});

		expectInOrder(
			body,
			'id-Admin',
			'role="note"',
			'data-role-drop="0"',
			'New level here',
			'id-Support',
			'data-role-drop="2"',
			'id-User',
			'Join this level',
			'data-role-drop="1"',
			'New level here'
		);
		expect(body.match(/New level here/g)).toHaveLength(2);
		expect(body.match(/Join this level/g)).toHaveLength(1);
		expect(body.match(/<li aria-hidden="true"/g)).toHaveLength(2);
		// The hovered level is highlighted solid, the other places stay dashed.
		expect(body).toMatch(/data-role-drop="2" class="[^"]*\boutline-solid\b/);
		// The gap rows have no height, so showing them never shifts the ladder; their drop band
		// floats over the spacing above, rail included.
		expect(body).toMatch(
			/<li aria-hidden="true" class="[^"]*\bh-0\b[^"]*"><div data-role-drop="0"/
		);
		expect(body).toMatch(/data-role-drop="0" class="[^"]*\babsolute\b[^"]*\binset-x-0\b/);
		expect(body).toMatch(
			/data-role-drop="0"[^>]*>(?:(?!<\/li>).)*?<span class="[^"]*\bborder-dashed\b(?![^"]*border-solid)/s
		);
		// The level's drop area reaches its offset outline, and its label takes the drop too, above
		// the band of the gap that overlaps it.
		expect(body).toMatch(/data-role-drop="2" class="[^"]*\bbefore:-inset-1\.5\b/);
		expect(body).toMatch(/class="absolute end-3 -top-3 z-20 [^"]*">Join this level/);
		expect(body).not.toContain('pointer-events-none');
	});

	it('shows no place without targets', () => {
		const { body } = render(RoleLadderSection, {
			props: {
				title: 'Platform',
				hint: 'Hint',
				listLabel: 'Platform roles',
				levels: [[ADMIN], [SUPPORT], [USER]],
				drag: ladderDrag()
			}
		});

		expect(body).not.toContain('data-role-drop');
		expect(body).not.toContain('New level here');
		expect(body).not.toContain('Join this level');
	});

	it('highlights No authority when the role can be dropped there', () => {
		const drag = ladderDrag({
			targets: { gaps: new Map(), levels: new Map(), noAuthority: { index: 4 } }
		});

		const shown = render(NoAuthorityLevel, { props: { roles: [], drag } }).body;
		const plain = render(NoAuthorityLevel, { props: { roles: [], drag: ladderDrag() } }).body;

		expect(shown).toContain('data-role-drop="4"');
		expect(shown).toContain('Join No authority');
		expect(plain).not.toContain('data-role-drop');
		expect(plain).not.toContain('Join No authority');
	});
});
