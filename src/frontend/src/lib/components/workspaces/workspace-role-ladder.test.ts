import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import * as m from '#lib/paraglide/messages';
import { textOf } from '../../../test-utils';
import WorkspaceRoles from './WorkspaceRoles.svelte';

describe('server-rendered workspace ladder', () => {
	it.each([true, false])(
		'renders tied cards and limits placement to owners (owner = %s)',
		(isOwner) => {
			const workspace = {
				tenantId: 'north',
				membershipId: 'member',
				name: 'North',
				isOwner,
				canManageMembers: isOwner,
				permissions: ['roles.view']
			};
			const inventory = {
				membershipId: workspace.membershipId,
				canManage: isOwner,
				revision: 'r1',
				grantablePermissions: isOwner ? ['roles.view'] : [],
				roles: ['Design', 'Support'].map((name) => ({
					id: name,
					name,
					rank: 1,
					permissions: [],
					holderCount: 1,
					assignmentLock: null
				}))
			};
			const { body } = render(WorkspaceRoles, { props: { workspace, inventory } });
			expect(textOf(body)).toContain(m.workspace_roles_sameLevel());
			for (const { name } of inventory.roles) {
				expect(textOf(body)).toContain(name);
				expect(body.includes(m.admin_roles_moveRoleNamed({ name }))).toBe(isOwner);
			}
		}
	);
});
