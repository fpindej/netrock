import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import { textOf } from '../../../test-utils';
import { createCooldown } from '#lib/state';
import type { AdminRole, CallerRoleAuthority, PermissionGroup } from '#lib/types';
import RolePermissionEditor from './RolePermissionEditor.svelte';
import RolePositionCard from './RolePositionCard.svelte';
import RoleLadderItem from './RoleLadderItem.svelte';
import RoleDeleteSection from './RoleDeleteSection.svelte';

// Server-render contracts for role detail (#603): the held-permission locks and the Position
// card, which shows levels in words and one read-only API rank. The layout itself (no horizontal
// scroll at 375px) needs a real browser; these pin the markup.

const GROUPS: PermissionGroup[] = [
	{
		category: 'Users',
		scope: 'Platform',
		permissions: ['platform.users.view', 'platform.users.view_pii']
	}
];

/** Whether the checkbox button of a rendered row carries the `disabled` attribute. */
function isCheckboxDisabled(row: string): boolean {
	return /<button[^>]*\sdisabled[\s=>]/.test(row);
}

/** The rendered markup of one permission row, from its label to the end of the label. */
function rowOf(body: string, permission: string): string {
	const start = body.lastIndexOf('<label', body.indexOf(`id="perm-${permission}"`));
	return body.slice(start, body.indexOf('</label>', start));
}

describe('RolePermissionEditor', () => {
	it('locks a permission the caller does not hold, with a linked reason', () => {
		const { body } = render(RolePermissionEditor, {
			props: {
				permissionGroups: GROUPS,
				selected: [],
				grantable: new Set(['platform.users.view']),
				onchange: () => {}
			}
		});

		const held = rowOf(body, 'platform.users.view');
		const unheld = rowOf(body, 'platform.users.view_pii');
		expect(isCheckboxDisabled(held)).toBe(false);
		expect(held).not.toContain('You do not hold this');
		expect(isCheckboxDisabled(unheld)).toBe(true);
		expect(unheld).toContain('aria-describedby="perm-platform.users.view_pii-reason"');
		expect(unheld).toContain('id="perm-platform.users.view_pii-reason"');
		expect(unheld).toContain('You do not hold this');
		// The id alone names the checkbox, so the reason is read once, as its description.
		expect(unheld).toContain('aria-labelledby="perm-platform.users.view_pii-name"');
		expect(unheld).toContain('id="perm-platform.users.view_pii-name"');
	});

	it('marks no row when grantable is null, as for a read-only editor', () => {
		const { body } = render(RolePermissionEditor, {
			props: {
				permissionGroups: GROUPS,
				selected: ['platform.users.view'],
				disabled: true,
				grantable: null,
				onchange: () => {}
			}
		});

		expect(body).not.toContain('You do not hold this');
		expect(isCheckboxDisabled(rowOf(body, 'platform.users.view'))).toBe(true);
		expect(isCheckboxDisabled(rowOf(body, 'platform.users.view_pii'))).toBe(true);
	});

	it('gives every row a 44px touch target and wraps long permission ids', () => {
		const { body } = render(RolePermissionEditor, {
			props: { permissionGroups: GROUPS, selected: [], grantable: null, onchange: () => {} }
		});

		for (const permission of ['platform.users.view', 'platform.users.view_pii']) {
			const row = rowOf(body, permission);
			expect(row).toContain('min-h-11');
			// Ids break anywhere only when they must, not mid-word on every narrow line.
			expect(row).toContain('[overflow-wrap:anywhere]');
			expect(row).not.toContain('break-all');
		}
	});

	it('keeps the lock reason under the id at every width', () => {
		const { body } = render(RolePermissionEditor, {
			props: {
				permissionGroups: GROUPS,
				selected: [],
				grantable: new Set(['platform.users.view']),
				onchange: () => {}
			}
		});

		const unheld = rowOf(body, 'platform.users.view_pii');
		expect(unheld).toContain('You do not hold this');
		expect(unheld).not.toMatch(/\bmd:flex-row\b/);
		expect(unheld).not.toMatch(/\bsm:flex-row\b/);
	});
});

/** Ranks no other number on the page could match, so a leaked rank is easy to spot. */
const RANKS = { superuser: 9000, admin: 4217, manager: 3109, reviewer: 2551, user: 1733 };

/** Creates a role as the roles list returns it: a custom platform role unless overridden. */
function makeRole(
	id: string,
	name: string,
	rank: number,
	overrides: Partial<AdminRole> = {}
): AdminRole {
	return {
		id,
		name,
		rank,
		isSystem: false,
		scope: 'Platform',
		userCount: 0,
		permissions: [],
		grantsAllPermissions: false,
		canManage: false,
		canEditDescription: false,
		heldByCaller: false,
		missingPermissions: [],
		...overrides
	};
}

/** A caller holding RoleManager and User, with RoleManager as their highest role. */
const ROLES: AdminRole[] = [
	makeRole('superuser', 'Superuser', RANKS.superuser, { isSystem: true, scope: 'Platform' }),
	makeRole('admin', 'Admin', RANKS.admin, { isSystem: true }),
	makeRole('role-manager', 'RoleManager', RANKS.manager, { heldByCaller: true }),
	makeRole('reviewer', 'Reviewer', RANKS.reviewer),
	makeRole('user', 'User', RANKS.user, { isSystem: true, heldByCaller: true }),
	makeRole('draft', 'Draft', 0)
];

const AUTHORITY: CallerRoleAuthority = {
	rank: RANKS.manager,
	highestRoles: [{ id: 'role-manager', name: 'RoleManager' }],
	canManageRoles: true,
	tenantRankCeiling: RANKS.superuser
};

/** Server-renders the Position card for a role of the list. */
function renderCard(
	roleId: string,
	overrides: {
		canMove?: boolean;
		roles?: AdminRole[];
		rolesLoadFailed?: boolean;
		authority?: CallerRoleAuthority | null;
	} = {}
): string {
	const role = ROLES.find((r) => r.id === roleId);
	if (!role) throw new Error(`No role ${roleId} in ROLES`);
	return render(RolePositionCard, {
		props: {
			role,
			roles: overrides.roles ?? ROLES,
			rolesLoadFailed: overrides.rolesLoadFailed ?? false,
			authority: overrides.authority === undefined ? AUTHORITY : overrides.authority,
			userCount: 2,
			canMove: overrides.canMove ?? false
		}
	}).body;
}

describe('RolePositionCard', () => {
	it('warns when caller authority is missing but keeps the role facts', () => {
		const text = textOf(renderCard('reviewer', { authority: null }));
		expect(text).toContain('Your level could not be loaded');
		expect(text).toContain('Reviewer');
	});

	it('says where the role sits in words, between its neighbouring levels', () => {
		const text = textOf(renderCard('reviewer'));
		expect(text).toContain('Below RoleManager · Above User');
	});

	it('names No authority for a role at rank 0', () => {
		const text = textOf(renderCard('draft'));
		expect(text).toContain('No authority');
		expect(text).toContain('Roles here grant permissions but outrank no one.');
		expect(text).toContain('Users whose highest role is Draft outrank no one.');
	});

	it('shows the API rank exactly once and no other rank number', () => {
		for (const [roleId, rank] of Object.entries({
			reviewer: RANKS.reviewer,
			admin: RANKS.admin,
			superuser: RANKS.superuser
		})) {
			const text = textOf(renderCard(roleId, { canMove: true }));
			expect(text.split(`API rank: ${rank}`).length - 1, roleId).toBe(1);
			for (const other of Object.values(RANKS)) {
				const count = text.split(String(other)).length - 1;
				expect(count, `${roleId}: ${other}`).toBe(other === rank ? 1 : 0);
			}
		}
	});

	it('shows the API rank even when the roles list failed to load', () => {
		const text = textOf(renderCard('reviewer', { roles: [], rolesLoadFailed: true }));
		expect(text).toContain('Could not load the other roles');
		expect(text).toContain(`API rank: ${RANKS.reviewer}`);
		expect(text).not.toContain('Below');
	});

	it('offers a 44px Move button only when the server lets the caller move the role', () => {
		const movable = renderCard('reviewer', { canMove: true });
		const button = movable.slice(movable.lastIndexOf('<button', movable.indexOf('Move role')));
		expect(button).toContain('aria-label="Move role Reviewer"');
		expect(button.match(/class="([^"]*)"/)?.[1]).toContain('min-h-11');

		expect(renderCard('reviewer', { canMove: false })).not.toContain('Move role');
	});

	it('leaves out Move while the roles list failed to load, as its preview needs the list', () => {
		const body = renderCard('reviewer', { canMove: true, roles: [], rolesLoadFailed: true });
		expect(body).not.toContain('Move role');
	});

	it('separates the roles of one level and marks them as links without hover', () => {
		const support = makeRole('support', 'Support Desk', RANKS.user);
		const body = renderCard('reviewer', { roles: [...ROLES, support] });
		expect(textOf(body)).toContain('User / Support Desk');
		expect(body).toMatch(/<span[^>]*aria-hidden="true"[^>]*>\/<\/span>/);
		const link = body.match(/<a [^>]*href="\/admin\/roles\/support"[^>]*>/)?.[0] ?? '';
		expect(link).toMatch(/class="[^"]*\bunderline\b/);
	});

	it('marks this role and the caller level as the roles page does', () => {
		const body = renderCard('reviewer');
		const own = body.slice(body.indexOf('aria-current="true"'));
		expect(textOf(own.slice(0, own.indexOf('</li>')))).toContain('Reviewer This role');

		// The You pin sits on RoleManager's level: the held role at the caller pin rank, not User.
		const manager = body.slice(body.lastIndexOf('<li', body.indexOf('/admin/roles/role-manager')));
		expect(manager.slice(0, manager.indexOf('</li>'))).toMatch(/lucide-map-pin[\s\S]*?You/);
		const user = body.slice(body.lastIndexOf('<li', body.indexOf('/admin/roles/user')));
		expect(user.slice(0, user.indexOf('</li>'))).not.toContain('lucide-map-pin');
	});

	it('keeps the This role marker on the own entry of a shared level', () => {
		const peer = makeRole('peer', 'Peer', RANKS.reviewer);
		const body = renderCard('reviewer', { roles: [...ROLES, peer] });
		const own = body.slice(body.indexOf('aria-current="true"'));
		const row = own.slice(0, own.indexOf('</li>'));
		expect(textOf(row)).toContain('Reviewer This role / Peer');
		// The name and the marker share one entry, which closes before the slash and the next role.
		const entry = row.match(
			/<span class="inline-flex[^"]*"><span[^>]*>Reviewer<\/span>[\s\S]*?<\/span>/
		);
		expect(entry?.[0]).toContain('This role');
		expect(entry?.[0]).not.toContain('/admin/roles/peer');
	});

	it('pads the text-only own entry so a wrapped name keeps clear of the row border', () => {
		const body = renderCard('reviewer');
		const own = body.slice(body.indexOf('aria-current="true"'));
		const entryClass = own.match(
			/<span class="(inline-flex[^"]*)"><span[^>]*>Reviewer<\/span>/
		)?.[1];
		expect(entryClass).toMatch(/\bpy-1\b/);
	});

	it('gives every level row the same height and border width', () => {
		const body = renderCard('reviewer');
		const list = body.slice(body.indexOf('<ol'), body.indexOf('</ol>'));
		const rows = [...list.matchAll(/<li class="([^"]*)"/g)]
			.map((match) => match[1] ?? '')
			.filter((classes) => classes.includes('rounded-md'));
		expect(rows.length).toBeGreaterThan(2);
		for (const classes of rows) {
			expect(classes).toMatch(/\bmin-h-12\b/);
			expect(classes).toMatch(/\bborder\b/);
			expect(classes).not.toMatch(/\bborder-2\b/);
			expect(classes).not.toMatch(/\bpy-/);
		}
	});

	it('shows the You badge as the roles page does, on the held role of the caller level', () => {
		const ladder = render(RoleLadderItem, {
			props: {
				role: makeRole('role-manager', 'RoleManager', RANKS.manager, { heldByCaller: true }),
				pinRank: RANKS.manager
			}
		}).body;
		const card = renderCard('reviewer');
		const badgeClass = (body: string) =>
			body
				.slice(body.lastIndexOf('<div class="', body.indexOf('lucide-map-pin')))
				.match(/^<div class="([^"]*)"/)?.[1];
		expect(badgeClass(card)).toBeDefined();
		expect(badgeClass(card)).toBe(badgeClass(ladder));

		// It follows the RoleManager link, inside the same entry, with the same screen reader text.
		const link = card.indexOf('/admin/roles/role-manager');
		const entry = card.slice(link, card.indexOf('</span>', card.indexOf('sr-only', link)));
		expect(textOf(`<a href="${entry}`)).toContain('RoleManager You : You hold this role');
	});

	it('closes the caller level with the You badge when its held role is not named', () => {
		const drafts = ['A', 'B', 'C', 'D'].map((name) =>
			makeRole(`draft-${name}`, `Draft ${name}`, 0, { heldByCaller: name === 'D' })
		);
		const authority: CallerRoleAuthority = { ...AUTHORITY, rank: 0, highestRoles: [] };
		const roles: AdminRole[] = [...ROLES.map((r) => ({ ...r, heldByCaller: false })), ...drafts];
		const body = renderCard('user', { roles, authority });
		const row = body.slice(body.lastIndexOf('<li', body.indexOf('No authority</span>')));
		const level = row.slice(0, row.indexOf('</li>'));
		expect(textOf(level)).toMatch(/\+\d more You$/);
		expect(level).toContain('ms-auto');
		expect(level).not.toContain('You hold this role');
	});

	it('names the impact of the role in words', () => {
		const text = textOf(renderCard('reviewer'));
		expect(text).toContain(
			'Users whose highest role is Reviewer outrank users whose highest role is User or Draft.'
		);
		expect(text).toContain('such as RoleManager, can manage users with Reviewer');
	});

	it('says more levels are hidden above the No authority level, never under it', () => {
		const text = textOf(renderCard('admin'));
		const more = text.indexOf('More levels below');
		expect(more).toBeGreaterThan(-1);
		expect(more).toBeLessThan(text.indexOf('No authority Draft'));
	});

	it('names the first few roles of a crowded level and counts the rest', () => {
		const drafts = ['A', 'B', 'C', 'D', 'E'].map((name) =>
			makeRole(`draft-${name}`, `Draft ${name}`, 0)
		);
		const text = textOf(renderCard('user', { roles: [...ROLES, ...drafts] }));
		expect(text).toContain('No authority Draft / Draft A / Draft B +3 more');
		expect(text).not.toContain('Draft E');
	});

	it('gives every role link in the position list a 44px touch target', () => {
		const body = renderCard('reviewer');
		const links = body.match(/<a [^>]*href="\/admin\/roles\/[^"]*"[^>]*>/g) ?? [];
		expect(links.length).toBeGreaterThan(0);
		for (const link of links) expect(link).toContain('min-h-11');
	});
});

describe('RoleDeleteSection', () => {
	const cooldown = createCooldown();

	it('names why delete is disabled while users hold the role', () => {
		const { body } = render(RoleDeleteSection, {
			props: { roleId: 'reviewer', roleName: 'Reviewer', cooldown, blocked: true, userCount: 3 }
		});
		expect(body).toContain('3 users hold this role. Remove it from them first.');
		expect(body).toContain('aria-describedby="role-delete-blocked"');
		expect(body).toContain('id="role-delete-blocked"');
	});

	it('shows no reason when the role can be deleted', () => {
		const { body } = render(RoleDeleteSection, {
			props: { roleId: 'reviewer', roleName: 'Reviewer', cooldown, blocked: false, userCount: 0 }
		});
		expect(body).not.toContain('hold this role');
		expect(body).not.toContain('role-delete-blocked');
	});
});
