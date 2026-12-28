import { expect, it } from 'vitest';
import { workspaceLinks } from './workspace-nav';

const owner = {
	tenantId: '00000000-0000-0000-0000-00000000000a',
	membershipId: '00000000-0000-0000-0000-00000000000c',
	name: 'North',
	permissions: [],
	canManageMembers: true,
	isOwner: true
};
const base = 't/' + owner.tenantId;
const url = (suffix = '') => new URL('http://localhost/' + base + suffix);

it.each([
	['', ''],
	['?view=members&page=4', '?view=members'],
	['?view=audit&member=abc&page=2', '?view=audit'],
	['?view=assistant', '?view=assistant'],
	['#workspace-roles', '#workspace-roles'],
	['/assistant?view=members', '/assistant'],
	['?view=unknown', '']
])('marks only the rendered workspace destination for %s', (suffix, target) => {
	const links = workspaceLinks(owner, url(suffix), { available: true, tabOpen: true });
	expect(links.filter((item) => item.active).map((item) => item.path)).toEqual([base + target]);
});

it('refuses missing and mismatched workspace authority', () => {
	expect(workspaceLinks(undefined, url())).toEqual([]);
	expect(workspaceLinks(owner, url('1'))).toEqual([]);
});

it('separates local role visibility and assistant use from ownership', () => {
	const access = { ...owner, canManageMembers: false, isOwner: false, permissions: ['roles.view'] };
	const links = workspaceLinks(access, url('?view=assistant'), { available: true, tabOpen: false });
	expect(links.map((item) => item.path)).toEqual([
		base,
		base + '#workspace-roles',
		base + '/assistant'
	]);
	expect(links[0]?.active).toBe(true);
	expect(links[2]?.panel).toBe(true);
	expect(workspaceLinks(owner, url()).map((item) => item.path)).not.toContain(base + '/assistant');
});

it('uses the verified delegation decision even without an independent role view grant', () => {
	const delegate = { ...owner, isOwner: false, permissions: ['workspace.members.manage'] };
	expect(workspaceLinks(delegate, url()).map((item) => item.path)).toEqual([
		base,
		base + '?view=members',
		base + '#workspace-roles'
	]);
	expect(
		workspaceLinks({ ...delegate, canManageMembers: false }, url()).map((item) => item.path)
	).toEqual([base]);
});

it('marks the server fallback when a policy read loses access', () => {
	const links = workspaceLinks(owner, url('?view=assistant'), undefined, 'overview');
	expect(links.filter((item) => item.active).map((item) => item.path)).toEqual([base]);
});

it('keeps checked links inactive on global pages without opening a workspace assistant panel', () => {
	const links = workspaceLinks(owner, new URL('https://localhost/profile?view=members'), {
		available: true,
		tabOpen: false
	});
	expect(links.some((link) => link.path === base + '?view=members')).toBe(true);
	expect(links.some((link) => link.active || link.panel)).toBe(false);
});

it('shows only the live chat for the same workspace on an account page', () => {
	const account = new URL('https://localhost/settings');
	const grant = { available: true, tabOpen: false, tenantId: owner.tenantId };
	expect(workspaceLinks(owner, account, grant).some((item) => item.panel)).toBe(true);
	expect(
		workspaceLinks(owner, account, { ...grant, tenantId: 'different' }).some((item) => item.panel)
	).toBe(false);
});
