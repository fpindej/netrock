import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { Component, ComponentProps } from 'svelte';
import { render } from 'svelte/server';
import { goto, refreshAll } from '$app/navigation';
import { browserClient } from '#lib/api';
import type * as AlertDialogModule from '#lib/components/ui/alert-dialog';
import { toast } from '#lib/components/ui/sonner';
import { createCooldown, type Cooldown } from '#lib/state';
import type { AdminUser } from '#lib/types';
import { buttonClassesFor } from '../../../test-utils';
import AccountInfoCard from './AccountInfoCard.svelte';
import AccountActions from './AccountActions.svelte';
import JobActionsCard from './JobActionsCard.svelte';
import RoleDeleteSection from './RoleDeleteSection.svelte';

// No DOM is installed, so the dialog mocks record the props the components pass. Root's props hold
// the live `open` binding and content, so rendering them again shows the state after a request.

type RootComponent = typeof AlertDialogModule.Root;
type RootProps = ComponentProps<RootComponent>;
type ActionProps = ComponentProps<typeof AlertDialogModule.Action>;

const mocks = vi.hoisted(() => ({ roots: [] as unknown[], actions: [] as unknown[] }));

vi.mock('#lib/components/ui/alert-dialog', async (importOriginal) => {
	const actual = await importOriginal<typeof AlertDialogModule>();
	const Root = (renderer: Parameters<RootComponent>[0], props: RootProps) => {
		mocks.roots.push(props);
		return actual.Root(renderer, props);
	};
	const Content = (
		renderer: Parameters<typeof actual.Content>[0],
		props: Parameters<typeof actual.Content>[1]
	) => actual.Content(renderer, { ...props, portalProps: { disabled: true } });
	const Action = (renderer: Parameters<typeof actual.Action>[0], props: ActionProps) => {
		mocks.actions.push(props);
		return actual.Action(renderer, props);
	};
	return { ...actual, Root, Content, Action };
});

const USER: AdminUser = {
	id: 'target',
	username: 't***@e***.com',
	email: 't***@e***.com',
	firstName: 'Jane',
	lastName: 'Doe',
	hasAvatar: false,
	emailConfirmed: true,
	lockoutEnabled: false,
	accessFailedCount: 0,
	isLockedOut: false,
	requiresOperatorRecovery: false,
	twoFactorEnabled: false,
	roles: ['User']
};

let cooldown: Cooldown;

async function openDialog(renderComponent: () => string, index: number) {
	const { Root } = await import('#lib/components/ui/alert-dialog');
	renderComponent();
	const root = mocks.roots[index] as RootProps;
	root.open = true;
	const show = () => render(Root as Component<RootProps>, { props: root }).body;
	return {
		show,
		isOpen: () => root.open,

		confirm: async () => {
			show();
			const { onclick, disabled } = mocks.actions.at(-1) as ActionProps;
			expect(disabled).toBe(false);
			await (onclick as unknown as () => Promise<void>)();
		},
		isActionDisabled: () => {
			show();
			return (mocks.actions.at(-1) as ActionProps).disabled;
		}
	};
}

const account = (user: AdminUser = USER) =>
	render(AccountActions, { props: { user, canManage: true, cooldown } }).body;

const CASES = [
	{
		name: 'disable 2FA',
		open: () =>
			openDialog(
				() =>
					render(AccountInfoCard, {
						props: {
							user: { ...USER, twoFactorEnabled: true },
							canManage: true,
							canManageTwoFactor: true,
							piiMasked: false,
							cooldown
						}
					}).body,
				0
			),
		method: 'POST',
		path: '/api/v1/admin/users/{id}/disable-2fa',
		params: { id: 'target' },
		body: { reason: null },
		target: 'Disable two-factor authentication for Jane Doe?',
		label: 'Disable 2FA',
		success: 'Two-factor authentication has been disabled',
		failure: 'Failed to disable two-factor authentication',
		navigations: [],
		reloads: 1
	},
	{
		name: 'user lock',
		open: () => openDialog(account, 0),
		method: 'POST',
		path: '/api/v1/admin/users/{id}/lock',
		params: { id: 'target' },
		target: 'Jane Doe will be signed out everywhere',
		label: 'Lock Account',
		success: 'User account locked',
		failure: 'Failed to lock user account',
		navigations: [],
		reloads: 1
	},
	{
		name: 'user delete',
		open: () => openDialog(account, 1),
		method: 'DELETE',
		path: '/api/v1/admin/users/{id}',
		params: { id: 'target' },
		target: 'delete the account of Jane Doe?',
		label: 'Delete',
		success: 'User account deleted',
		failure: 'Failed to delete user account',
		navigations: [['/admin/users']],
		reloads: 0
	},
	{
		name: 'role delete',
		open: () =>
			openDialog(
				() =>
					render(RoleDeleteSection, {
						props: { roleId: 'role-id', roleName: 'Reviewer', cooldown }
					}).body,
				0
			),
		method: 'DELETE',
		path: '/api/v1/admin/roles/{id}',
		params: { id: 'role-id' },
		target: 'delete the role Reviewer?',
		label: 'Delete',
		success: 'Role deleted successfully',
		failure: 'Failed to delete role',
		navigations: [['/admin/roles']],
		reloads: 0
	},
	{
		name: 'job delete',
		open: () =>
			openDialog(
				() => render(JobActionsCard, { props: { jobId: 'cleanup-tokens', isPaused: false } }).body,
				0
			),
		method: 'DELETE',
		path: '/api/v1/admin/jobs/{jobId}',
		params: { jobId: 'cleanup-tokens' },
		target: 'delete the job cleanup-tokens?',
		label: 'Delete',
		success: 'Job deleted successfully.',
		failure: 'Failed to delete job.',
		navigations: [['/admin/jobs']],
		reloads: 0
	}
] as const;

beforeEach(() => {
	mocks.roots = [];
	mocks.actions = [];
	cooldown = createCooldown();
	vi.mocked(goto).mockReset();
	vi.mocked(refreshAll).mockReset();
	vi.spyOn(toast, 'success').mockReturnValue('');
	vi.spyOn(toast, 'error').mockReturnValue('');
});

describe.each(CASES)('$name confirmation', (c) => {
	const mockRequest = () => vi.spyOn(browserClient, c.method);

	it('names its target in an alert dialog and sends nothing until confirmed', async () => {
		const request = mockRequest();
		const body = (await c.open()).show();

		expect(body).toContain('role="alertdialog"');
		expect(body).toContain(c.target);
		expect(buttonClassesFor(body, 'Cancel')).toContain('min-h-11');
		expect(request).not.toHaveBeenCalled();
	});

	it('closes after a successful request', async () => {
		const request = mockRequest().mockResolvedValue({ response: new Response(null) } as never);
		const dialog = await c.open();
		await dialog.confirm();

		expect(request).toHaveBeenCalledExactlyOnceWith(c.path, {
			params: { path: c.params },
			...('body' in c ? { body: c.body } : {})
		});
		expect(dialog.isOpen()).toBe(false);
		expect(toast.success).toHaveBeenCalledWith(c.success);
		expect(vi.mocked(goto).mock.calls).toEqual(c.navigations);
		expect(refreshAll).toHaveBeenCalledTimes(c.reloads);
	});

	it.each([
		[
			'failed',
			() => Promise.resolve({ response: new Response(null, { status: 500 }), error: undefined })
		],
		['thrown', () => Promise.reject(new TypeError('Failed to fetch'))]
	])('stays open and usable after a %s request', async (_kind, respond) => {
		const request = mockRequest().mockImplementation(respond as never);
		const dialog = await c.open();
		await dialog.confirm();

		expect(toast.error).toHaveBeenCalledExactlyOnceWith(c.failure);
		expect(toast.success).not.toHaveBeenCalled();
		expect(goto).not.toHaveBeenCalled();
		expect(refreshAll).not.toHaveBeenCalled();
		expect(dialog.isOpen()).toBe(true);
		expect(dialog.show()).not.toContain('animate-spin');

		await dialog.confirm();
		expect(request).toHaveBeenCalledTimes(2);
	});

	it('disables the button while the request runs', async () => {
		const { promise, resolve } = Promise.withResolvers();
		mockRequest().mockReturnValue(promise as never);
		const dialog = await c.open();
		const confirmed = dialog.confirm();

		await vi.waitFor(() => expect(dialog.isActionDisabled()).toBe(true));
		expect(dialog.show()).toContain('animate-spin');
		resolve({ response: new Response(null) });
		await confirmed;
	});
});

describe('AccountActions target name', () => {
	it('falls back to the username as the server sent it, masked without PII access', async () => {
		const unnamed = { ...USER, firstName: null, lastName: null };
		const dialog = await openDialog(() => account(unnamed), 0);

		expect(dialog.show()).toContain('t***@e***.com will be signed out everywhere');
	});
});

describe('lost access and stale assignments', () => {
	it.each([
		[403, 'admin_hierarchy_insufficient'],
		[400, 'roles_role_has_users'],
		[404, 'roles_role_not_found']
	])('reloads decisions on %s with %s', async (status, code) => {
		const action = CASES.find(
			(c) =>
				c.path ===
				(code.startsWith('roles_') ? '/api/v1/admin/roles/{id}' : '/api/v1/admin/users/{id}')
		)!;
		vi.spyOn(browserClient, 'DELETE').mockResolvedValue({
			response: new Response(null, { status }),
			error: { code }
		} as never);
		const dialog = await action.open();
		await dialog.confirm();
		expect(refreshAll).toHaveBeenCalledOnce();
		expect(toast.error).toHaveBeenCalledOnce();
		expect(goto).not.toHaveBeenCalled();
	});
});

it('blocks even a previously opened delete confirmation with permission edits', async () => {
	const request = vi.spyOn(browserClient, 'DELETE');
	const show = () =>
		render(RoleDeleteSection, {
			props: { roleId: 'r', roleName: 'Reviewer', cooldown, permissionsDirty: true }
		}).body;
	const dialog = await openDialog(show, 0);
	expect(show()).toContain('Save or discard permission changes');
	expect(dialog.isActionDisabled()).toBe(true);
	const { onclick } = mocks.actions.at(-1) as ActionProps;
	await (onclick as unknown as () => Promise<void>)();
	expect(request).not.toHaveBeenCalled();
});

it('keeps recovery controls outside the destructive group', () => {
	const [access, danger] = account({ ...USER, isLockedOut: true }).split('Danger Zone');
	expect(access).toContain('Unlock Account');
	expect(access).toContain('Send Password Reset');
	expect(danger).toContain('Delete Account');
	expect(danger).not.toContain('invitation');
});
