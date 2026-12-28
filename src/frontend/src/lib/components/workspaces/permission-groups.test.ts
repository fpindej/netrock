import { describe, expect, it } from 'vitest';
import * as m from '#lib/paraglide/messages';
import { groupWorkspacePermissions } from './permission-groups';

describe('groupWorkspacePermissions', () => {
	it('groups only the given keys, in their given order', () => {
		expect(
			groupWorkspacePermissions([
				'roles.view',
				'assistant.use',
				'assistant.premium',
				'assistant.history'
			])
		).toEqual([
			{ category: m.workspace_roles_group_roles(), permissions: ['roles.view'] },
			{
				category: m.workspace_roles_group_assistant(),
				permissions: ['assistant.use', 'assistant.premium', 'assistant.history']
			}
		]);
	});

	it('orders families by their first key and omits empty ones', () => {
		expect(groupWorkspacePermissions(['assistant.use', 'roles.view'])).toEqual([
			{ category: m.workspace_roles_group_assistant(), permissions: ['assistant.use'] },
			{ category: m.workspace_roles_group_roles(), permissions: ['roles.view'] }
		]);
		expect(groupWorkspacePermissions(['assistant.use'])).toEqual([
			{ category: m.workspace_roles_group_assistant(), permissions: ['assistant.use'] }
		]);
	});

	it('keeps unknown keys under a trailing Other group instead of hiding them', () => {
		expect(
			groupWorkspacePermissions(['billing.view', 'roles.view', 'standalone', '.dotfirst'])
		).toEqual([
			{ category: m.workspace_roles_group_roles(), permissions: ['roles.view'] },
			{
				category: m.workspace_roles_group_other(),
				permissions: ['billing.view', 'standalone', '.dotfirst']
			}
		]);
	});

	it('drops duplicates and returns no groups for no keys', () => {
		expect(groupWorkspacePermissions(['roles.view', 'roles.view'])).toEqual([
			{ category: m.workspace_roles_group_roles(), permissions: ['roles.view'] }
		]);
		expect(groupWorkspacePermissions([])).toEqual([]);
	});
});
