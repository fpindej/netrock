import axe from 'axe-core';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { cdp, page, userEvent } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { goto, refreshAll } from '$app/navigation';
import { page as route } from '$app/state';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import * as m from '#lib/paraglide/messages';
import type { User, AdminUser } from '#lib/types';
import { MAIN_CONTENT_ID } from '#lib/utils/navigation-focus.ts';
import { rememberWorkspaceSelection } from '#lib/utils/workspace-navigation.ts';
import Workspace from './test-fixtures/Workspace.svelte';
import '../../styles/index.css';
import 'flag-icons/css/flag-icons.min.css';

const put = vi.hoisted(() => vi.fn());
const post = vi.hoisted(() => vi.fn());
const get = vi.hoisted(() => vi.fn());
vi.mock('#lib/api/client.ts', () => ({ browserClient: { GET: get, POST: post, PUT: put } }));

const permissions = {
	member: [],
	admin: ['platform.users.view', 'platform.roles.view'],
	operator: ['platform.users.view', 'jobs.view', 'audit.view', 'oauth_providers.view']
};
type Audience = keyof typeof permissions;
function account(audience: Audience): User {
	return {
		id: '00000000-0000-0000-0000-000000000001',
		firstName: 'Ada',
		lastName: 'Example',
		email: 'ada@example.com',
		username: 'ada@example.com',
		roles: ['Member'],
		permissions: [...permissions[audience]],
		hasAvatar: false,
		emailConfirmed: true,
		twoFactorEnabled: true,
		hasPassword: true,
		linkedProviders: []
	};
}

const activity = ['LoginSuccess', 'LoginSuccess', 'Logout'].map((action, index) => ({
	action,
	id: String(index),
	userId: account('member').id,
	createdAt: new Date(2026, 3, 14, 9 - index).toISOString()
}));
const audit = { items: activity, totalCount: activity.length };
const responses = new Map<string, unknown>([
	['/api/users/me/audit', audit],
	['/api/v1/assistant/personal-keys', { allowed: false, keys: [] }],
	['/api/users/me/sessions', { activeCount: 2 }],
	['/api/v1/admin/audit', audit],
	[
		'/api/v1/admin/jobs',
		[
			{
				id: 'sample-task',
				lastRunOutcome: 'Failed',
				cron: '0 12 * * *',
				isPaused: false,
				nextExecution: new Date(2026, 3, 14, 12).toISOString()
			}
		]
	],
	['/api/v1/admin/oauth-providers', [{ isEnabled: true }]],
	[
		'/api/v1/admin/users',
		{
			totalCount: 48,
			items: ['Sofia', 'Eli', 'Nina', 'Jan'].map((firstName, i) => ({
				...account('member'),
				id: String(i),
				firstName,
				email: 'masked@example.com',
				createdAt: new Date(2026, 3, 14, 9 - i).toISOString()
			}))
		}
	],
	['/api/v1/admin/roles', [{}, {}]]
]);

function fixture(
	path: string,
	options?: { params?: { query?: { pendingInvitationsOnly?: boolean } } }
) {
	if (path === '/api/v1/t/{tenantId}/authority')
		return { data: route.data.workspace, response: new Response() };
	if (path === '/api/v1/admin/users' && options?.params?.query?.pendingInvitationsOnly)
		return { data: { totalCount: 2, items: [] }, response: new Response() };
	if (path === '/api/v1/admin/jobs' && innerWidth === 320)
		return {
			data: [{ id: 'sample-task', lastRunOutcome: 'Unknown', isPaused: false }],
			response: new Response()
		};
	return {
		data: responses.get(path),
		response: new Response(null, { status: responses.has(path) ? 200 : 404 })
	};
}

const originalLocale = getLocale;
const root = document.documentElement;
beforeEach(() => {
	sessionStorage.removeItem('workspace-navigation');
	vi.setSystemTime(new Date(2026, 3, 14, 10));
	route.url = new URL('http://localhost/dashboard');
	route.params = {};
	overwriteGetLocale(() => 'en');
	get.mockReset().mockImplementation(fixture);
	post.mockReset();
	put.mockReset();
});
afterEach(() => {
	vi.useRealTimers();
	overwriteGetLocale(originalLocale);
	root.classList.remove('dark');
	delete root.dataset.palette;
});

function content() {
	return document.getElementById(MAIN_CONTENT_ID)!;
}

// A partially transparent entrance animation produces spurious axe contrast failures.
async function settle() {
	await document.fonts.ready;
	await Promise.allSettled(
		document
			.getAnimations()
			.filter((a) => a.effect?.getComputedTiming().endTime !== Infinity)
			.map((a) => a.finished)
	);
}

async function capture(name: string) {
	if (import.meta.env.VITE_WORKSPACE_SCREENSHOTS === '1') {
		await settle();
		await page.screenshot({ path: '../../../test-results/workspace/' + name + '.png' });
	}
}

async function checkAccessibility() {
	const { violations } = await axe.run(document.querySelector('[data-slot="sidebar-wrapper"]')!);
	expect(
		violations
			.filter((v) => v.impact === 'critical' || v.impact === 'serious')
			.map((v) => [v.id, v.nodes.map((n) => [n.target, n.failureSummary])])
	).toEqual([]);
}

function checkHomeLayout(main: HTMLElement, width: number) {
	expect(main.scrollWidth).toBe(main.clientWidth);
	expect(root.scrollWidth).toBe(width);
	const canvas = main.querySelector('.workspace-canvas')!.getBoundingClientRect();
	expect(canvas.width).toBeLessThanOrEqual(1600);
	const bounds = main.getBoundingClientRect();
	expect(canvas.left - bounds.left).toBeCloseTo(bounds.right - canvas.right, 0);
	// The figures fill the workspace even when the assistant is unavailable.
	const figures = main.querySelector('dl')!.getBoundingClientRect();
	expect(figures.left).toBeCloseTo(canvas.left, 0);
	expect(figures.right).toBeCloseTo(canvas.right, 0);
	const labels = Array.from(main.querySelectorAll('dt'));
	expect(labels.length).toBeGreaterThan(0);
	for (const label of labels) expect(label.scrollWidth).toBe(label.clientWidth);
	const values = Array.from(main.querySelectorAll('dd'));
	for (const value of values) {
		expect(value.getBoundingClientRect().top).toBeCloseTo(
			values[0]!.getBoundingClientRect().top,
			0
		);
		expect(value.scrollWidth).toBe(value.clientWidth);
	}
	const panels = Array.from(
		main.querySelectorAll('.workspace-canvas > .grid > .self-stretch'),
		(el) => el.getBoundingClientRect()
	);
	expect(panels).toHaveLength(2);
	const first = panels[0]!;
	const last = panels.at(-1)!;
	if (canvas.width >= 864) {
		expect(first.top).toBeCloseTo(last.top, 0);
		expect(first.bottom).toBeCloseTo(last.bottom, 0);
		expect(last.left - first.right).toBeCloseTo(20, 0);
	} else expect(last.top).toBeGreaterThan(first.bottom);
}

function checkDestinations(main: HTMLElement, audience: Audience, width: number) {
	const destinations = {
		member: ['/profile', '/settings#security'],
		admin: ['/admin/users', '/admin/roles'],
		operator: ['/admin/jobs', '/admin/audit', '/admin/oauth-providers']
	};
	for (const href of destinations[audience]) {
		const target = href === '/admin/jobs' && width !== 320 ? '/admin/jobs/sample-task' : href;
		const link = main.querySelector('a[href="' + target + '"]');
		expect(link?.getBoundingClientRect().height).toBeGreaterThanOrEqual(44);
	}
	for (const link of main.querySelectorAll<HTMLAnchorElement>('a[href^="/admin/"]')) {
		expect(
			destinations[audience].some(
				(path) => link.pathname === path || link.pathname.startsWith(path + '/')
			)
		).toBe(true);
	}
	if (audience === 'admin')
		expect(
			main.querySelector('a[href="/admin/users?pending=true"]')?.getBoundingClientRect().height
		).toBeGreaterThanOrEqual(44);
	if (width >= 768) {
		const sidebar = document.querySelector('[data-slot="sidebar-inner"]')!;
		expect(sidebar.querySelector('[aria-current="page"]')?.getAttribute('href')).toBe('/dashboard');
		const adminLinks = Array.from(sidebar.querySelectorAll('a[href^="/admin/"]'), (a) =>
			a.getAttribute('href')
		);
		const expected = {
			member: [],
			admin: ['/admin/users', '/admin/roles'],
			operator: ['/admin/users', '/admin/jobs', '/admin/audit', '/admin/oauth-providers']
		};
		expect(adminLinks).toEqual(expected[audience]);
	} else {
		for (const button of document.querySelectorAll('main > header button')) {
			expect(button.getBoundingClientRect().height).toBeGreaterThanOrEqual(44);
		}
	}
	const requests = get.mock.calls.map(([path]) => path);
	if (audience === 'member')
		expect(requests.some((path) => path.startsWith('/api/v1/admin/'))).toBe(false);
	if (audience !== 'operator') expect(requests).not.toContain('/api/v1/admin/audit');
}

const sizes = [
	[320, 640, 'operator', 'cs', 'pine', true],
	[375, 812, 'member', 'en', 'iris', false],
	[667, 320, 'admin', 'cs', 'lagoon', false],
	[768, 1024, 'operator', 'cs', 'iris', true],
	[1024, 768, 'admin', 'en', 'pine', false],
	[1440, 900, 'member', 'en', 'lagoon', true],
	[1440, 900, 'admin', 'cs', 'iris', false],
	[1440, 900, 'operator', 'en', 'pine', false],
	[2560, 1440, 'operator', 'cs', 'lagoon', true]
] as const;
it.each(sizes)('%ix%i %s %s %s dark=%s', async (width, height, audience, locale, palette, dark) => {
	await page.viewport(width, height);
	overwriteGetLocale(() => locale);
	root.dataset.palette = palette;
	root.classList.toggle('dark', dark);
	const user = account(audience);
	if (width === 320) user.firstName = 'AlexandraKateřinaMaxmiliána';
	const screen = await render(Workspace, { user });
	await expect
		.element(screen.getByRole('heading', { level: 1, name: new RegExp(user.firstName!) }))
		.toBeVisible();
	if (audience === 'admin') await expect.element(screen.getByText('Sofia Example')).toBeVisible();
	if (audience !== 'admin')
		await expect.element(screen.getByText(m.home_signIns({ count: 2 }))).toBeVisible();
	await settle();
	const main = content();
	checkHomeLayout(main, width);
	checkDestinations(main, audience, width);
	if (width === 667) {
		const lastAction = main.querySelector<HTMLAnchorElement>('a[href="/admin/roles"]')!;
		lastAction.focus();
		expect(lastAction.getBoundingClientRect().bottom).toBeLessThanOrEqual(height);
		main.scrollTop = 0;
		window.scrollTo(0, 0);
		lastAction.blur();
	}
	await capture(audience + '-' + width);
	await checkAccessibility();
});

it('renders a zero session count without hiding the figure', async () => {
	get.mockImplementation((path: string) =>
		path === '/api/users/me/sessions'
			? { data: { activeCount: 0 }, response: new Response() }
			: fixture(path)
	);
	const screen = await render(Workspace, { user: account('member') });
	const label = screen.getByText(m.home_sessions(), { exact: true });
	await expect.element(label).toBeVisible();
	await vi.waitFor(() => expect(label.element().nextElementSibling?.textContent.trim()).toBe('0'));
});

it('retries failed activity with the keyboard and shows an empty result', async () => {
	await page.viewport(375, 812);
	let attempts = 0;
	get.mockImplementation((path: string) => {
		if (path !== '/api/users/me/audit') return fixture(path);
		return ++attempts === 1
			? { response: new Response(null, { status: 503 }) }
			: { response: new Response(), data: { items: [], totalCount: 0 } };
	});
	const screen = await render(Workspace, { user: account('member') });
	const retry = screen.getByRole('button', { name: m.error_tryAgain() });
	await expect.element(retry).toBeVisible();
	await capture('activity-failure');
	(retry.element() as HTMLElement).focus();
	await userEvent.keyboard('{Enter}');
	await expect.element(screen.getByText(m.home_empty())).toBeVisible();
	await expect.element(retry).not.toBeInTheDocument();
	expect(attempts).toBe(2);
});

it('keeps the rest of Home usable when activity access is denied', async () => {
	await page.viewport(375, 812);
	get.mockImplementation((path: string) =>
		path === '/api/users/me/audit'
			? { response: new Response(null, { status: 403 }) }
			: fixture(path)
	);
	const screen = await render(Workspace, { user: account('member') });
	await expect.element(screen.getByText(m.settings_activityLog_loadError())).toBeVisible();
	await expect
		.element(screen.getByRole('button', { name: m.error_tryAgain() }))
		.not.toBeInTheDocument();
	expect(content().querySelector('a[href="/profile"]')).toBeVisible();
	await capture('activity-denied');
});

it('removes platform actions, navigation and shared activity after access changes', async () => {
	await page.viewport(1440, 900);
	const screen = await render(Workspace, { user: account('operator') });
	await expect
		.element(screen.getByRole('link', { name: m.nav_adminAudit(), exact: true }))
		.toBeVisible();
	await expect.element(screen.getByRole('heading', { name: m.home_recent() })).toBeVisible();
	get.mockClear();
	await screen.rerender({ user: account('member') });
	await expect.element(screen.getByRole('heading', { name: m.home_personal() })).toBeVisible();
	expect(document.querySelector('a[href^="/admin/"]')).toBeNull();
	expect(get.mock.calls.some(([path]) => path.startsWith('/api/v1/admin/'))).toBe(false);
});

it('keeps drawer links touch-sized on a narrow phone', async () => {
	await page.viewport(320, 640);
	await cdp().send('Emulation.setTouchEmulationEnabled', { enabled: true });
	try {
		const screen = await render(Workspace, { user: account('operator') });
		await screen.getByRole('button', { name: m.shortcuts_toggleSidebar() }).click();
		const drawer = screen.getByRole('dialog', { name: m.commandPalette_navigation() });
		await expect
			.element(drawer.getByRole('link', { name: m.nav_adminJobs(), exact: true }))
			.toBeVisible();
		await settle();
		for (const link of drawer.element().querySelectorAll('a[href]')) {
			expect(link.getBoundingClientRect().height).toBeGreaterThanOrEqual(44);
		}
		await userEvent.keyboard('{Escape}');
		await expect.element(drawer).not.toBeInTheDocument();
	} finally {
		await cdp().send('Emulation.setTouchEmulationEnabled', { enabled: false });
	}
});

it('keeps search keyboard accessible with a collapsed sidebar and reduced motion', async () => {
	await page.viewport(1024, 768);
	await cdp().send('Emulation.setEmulatedMedia', {
		features: [{ name: 'prefers-reduced-motion', value: 'reduce' }]
	});
	try {
		const screen = await render(Workspace, { user: account('admin') });
		expect(getComputedStyle(content().firstElementChild!).animationName).toBe('none');
		const trigger = screen.getByRole('button', { name: m.shortcuts_toggleSidebar() });
		(trigger.element() as HTMLElement).focus();
		await userEvent.keyboard('{Enter}');
		await expect.element(trigger).toHaveAttribute('aria-expanded', 'false');
		const rail = document.querySelector('[data-slot="sidebar-container"]')!;
		expect(getComputedStyle(rail).transitionDuration).toBe('0s');
		await settle();
		expect(content().clientWidth).toBeGreaterThan(864);
		await capture('collapsed');
		await userEvent.keyboard('{Shift>}{Tab}{/Shift}');
		const search = screen.getByRole('button', { name: m.shortcuts_commandPalette() });
		await expect.element(search).toHaveFocus();
		await userEvent.keyboard('{Enter}');
		const dialog = screen.getByRole('dialog');
		await expect.element(dialog.getByRole('combobox')).toHaveFocus();
		expect(getComputedStyle(dialog.element()).transitionDuration).toBe('0s');
		await expect.element(dialog.getByText(m.nav_adminUsers())).toBeVisible();
		await expect.element(dialog.getByText(m.nav_adminJobs())).not.toBeInTheDocument();
		await userEvent.keyboard('{Escape}');
		await expect.element(search).toHaveFocus();
	} finally {
		await cdp().send('Emulation.setEmulatedMedia', { features: [] });
	}
});

it.each([375, 1440])('keeps a large read-only Users result usable at %i px', async (width) => {
	await page.viewport(width, 812);
	route.url = new URL('http://localhost/admin/users');
	overwriteGetLocale(() => 'cs');
	const rows: AdminUser[] = Array.from({ length: 50 }, (_, i) => ({
		...account('member'),
		id: String(i),
		firstName: 'AlexandraKateřinaMaxmiliána',
		lastName: 'Nováková ' + i,
		username: 'masked@example.com',
		email: 'masked@example.com',
		isLockedOut: i === 0,
		requiresOperatorRecovery: false,
		lockoutEnabled: true,
		accessFailedCount: 0
	}));
	const user = account('admin');
	const screen = await render(Workspace, { user, rows });
	await expect
		.element(screen.getByRole('searchbox', { name: m.admin_users_searchByNamePlaceholder() }))
		.toBeVisible();
	await expect
		.element(screen.getByRole('button', { name: m.admin_users_inviteUser() }))
		.not.toBeInTheDocument();
	expect(content().scrollWidth).toBe(content().clientWidth);
	expect(content().querySelector('table')!.checkVisibility()).toBe(width === 1440);
	await settle();
	await checkAccessibility();
	await capture('users-' + width);
	const last = screen.getByRole('link', { name: /Nováková 49$/ });
	await expect.element(last).toBeVisible();
	(last.element() as HTMLElement).focus();
	await expect.element(last).toHaveFocus();
	expect(last.element().getBoundingClientRect().bottom).toBeLessThanOrEqual(innerHeight);
	await screen.rerender({ user, rows: [] });
	await expect.element(screen.getByText(m.admin_users_noResults())).toBeVisible();
	await expect.element(last).not.toBeInTheDocument();
	await capture('empty-' + width);
});

it.each([375, 1440])('removes the assistant during an active response at %i px', async (width) => {
	await page.viewport(width, 900);
	root.dataset.palette = 'pine';
	root.classList.toggle('dark', width === 375);
	const original = route.route;
	route.route = { id: '/(app)/t/[tenantId]' };
	const oldUrl = route.url;
	const oldParams = route.params;
	route.url = new URL('http://localhost/t/' + first);
	route.params = { tenantId: first };
	const workspace = {
		tenantId: first,
		membershipId: memberId,
		name: 'North Studio',
		permissions: ['assistant.use'],
		canManageMembers: false,
		isOwner: false
	};
	const status = {
		isAvailable: true,
		membershipId: memberId,
		provider: 'Gateway',
		model: 'Atlas',
		models: { Gateway: ['Atlas'] },
		platformKeyRevisions: { Gateway: '00000000-0000-0000-0000-000000000001' },
		personalModels: {},
		usedToday: 0,
		userLimit: 10,
		sharedLimitReached: false,
		historyEnabled: false
	};
	const user = account('member');

	let available = true;
	get.mockImplementation(async (path: string) => {
		if (path === '/api/v1/t/{tenantId}/authority')
			return { data: workspace, response: new Response() };
		if (path === '/api/users/me') return { data: user, response: new Response() };
		if (path === '/api/v1/t/{tenantId}/assistant/status')
			return { data: { ...status, isAvailable: available }, response: new Response() };
		return fixture(path);
	});
	let signal: AbortSignal | undefined;
	post.mockImplementationOnce((_path: string, init: { signal: AbortSignal }) => {
		signal = init.signal;
		return new Promise((_resolve, reject) =>
			init.signal.addEventListener('abort', () => reject(init.signal.reason), { once: true })
		);
	});
	try {
		const screen = await render(Workspace, {
			user,
			workspace,
			destinations: sameName,
			assistantStatus: status,
			assistantAvailable: true
		});
		const trigger = screen.getByRole('button', { name: m.assistant_help_open() });
		await trigger.click();
		const panel = screen.getByRole('dialog', { name: m.assistant_help_title() });
		await expect.element(panel).toBeVisible();
		await capture('assistant-' + width);
		expect(panel.element().scrollWidth).toBe(panel.element().clientWidth);
		const input = screen.getByLabelText(m.assistant_help_questionLabel());
		await input.fill('Where can I turn on two-factor authentication?');
		await userEvent.keyboard('{Enter}');
		await vi.waitFor(() => expect(signal).toBeDefined());
		available = false;
		window.dispatchEvent(new Event('focus'));
		await expect.element(panel).not.toBeInTheDocument();
		await expect.element(trigger).not.toBeInTheDocument();
		expect(signal?.aborted).toBe(true);
		expect(content().scrollWidth).toBeLessThanOrEqual(content().clientWidth);
	} finally {
		route.route = original;
		route.url = oldUrl;
		route.params = oldParams;
		post.mockReset();
	}
});

it.each([
	['profile', 320, 'cs', 'pine', false],
	['profile', 1440, 'en', 'iris', true],
	['settings', 768, 'cs', 'lagoon', true],
	['settings', 2560, 'en', 'pine', false]
] as const)(
	'checks %s landmarks and touch controls at %i',
	async (name, width, locale, palette, dark) => {
		await page.viewport(width, 900);
		route.url = new URL('http://localhost/' + name);
		overwriteGetLocale(() => locale);
		root.dataset.palette = palette;
		root.classList.toggle('dark', dark);
		await cdp().send('Emulation.setTouchEmulationEnabled', { enabled: true });
		try {
			const screen = await render(Workspace, { user: account('member') });
			await settle();
			const main = content();
			expect(main.scrollWidth).toBe(main.clientWidth);
			if (width >= 768)
				await expect
					.element(screen.getByRole('navigation', { name: m.commandPalette_navigation() }))
					.toBeVisible();
			const { violations } = await axe.run(document.body);
			expect(violations.map((v) => [v.id, v.nodes.map((n) => n.target)])).toEqual([]);
			for (const field of main.querySelectorAll('input:not([type=hidden]):not([type=file])')) {
				if (field.getBoundingClientRect().width)
					expect(field.getBoundingClientRect().height).toBeGreaterThanOrEqual(44);
			}
			await capture(name + '-' + width);
			if (name === 'profile') {
				const country = screen.getByRole('button', { name: new RegExp(m.country_cz()) });
				expect(country.element().getBoundingClientRect().height).toBeGreaterThanOrEqual(44);
				await country.click();
				const item = screen.getByRole('menuitem', { name: new RegExp(m.country_sk()) });
				await expect.element(item).toBeVisible();
				await settle();
				expect(item.element().getBoundingClientRect().height).toBeGreaterThanOrEqual(44);
				await userEvent.keyboard('{Escape}');
				await expect.element(country).toHaveFocus();
			}
		} finally {
			await cdp().send('Emulation.setTouchEmulationEnabled', { enabled: false });
		}
	}
);

const first = '00000000-0000-0000-0000-00000000000a';
const second = '00000000-0000-0000-0000-00000000000b';
const memberId = '00000000-0000-0000-0000-00000000000c';
const roleId = '00000000-0000-0000-0000-00000000000d';
const inventory = {
	revision: 'r1',
	canManage: true,
	membershipId: memberId,
	grantablePermissions: [
		'assistant.history',
		'assistant.personal_keys',
		'assistant.premium',
		'assistant.restricted',
		'assistant.use',
		'roles.view',
		'workspace.members.manage'
	],
	roles: [
		{
			id: roleId,
			name: 'Support',
			rank: 0,
			permissions: ['roles.view'],
			assignmentLock: null,
			holderCount: 0
		},
		{
			id: '00000000-0000-0000-0000-00000000000e',
			name: 'Design',
			rank: 0,
			permissions: ['roles.view', 'assistant.use'],
			assignmentLock: null,
			holderCount: 3
		}
	]
};
const sameName = [
	{ tenantId: first, name: 'North Studio' },
	{ tenantId: second, name: 'North Studio' }
];

it.each(['same', 'account', 'membership', 'tenant', 'removed'])(
	'keeps only matching links during a delayed account check (%s)',
	async (change) => {
		await page.viewport(1440, 900);
		const { screen, workspace } = await roleFixture(true);
		const user = account('member');
		const pending = Promise.withResolvers<Response>();
		const request = vi.fn(() => pending.promise);
		vi.stubGlobal('fetch', request);
		try {
			if (change === 'account') user.id = roleId;
			if (change === 'membership')
				rememberWorkspaceSelection(user.id, { ...workspace, membershipId: roleId });
			if (change === 'tenant')
				rememberWorkspaceSelection(user.id, { tenantId: second, membershipId: roleId });
			route.url = new URL('http://localhost/profile');
			await screen.rerender({
				user,
				workspace: undefined,
				roles: null,
				destinations: change === 'removed' ? [] : sameName
			});
			const members = screen.getByRole('link', { name: m.workspace_members(), exact: true });
			if (change === 'same') {
				await expect.element(members).toBeVisible();
				expect(request).toHaveBeenCalledOnce();
			} else {
				await expect.element(members).not.toBeInTheDocument();
			}
			pending.resolve(new Response(null, { status: 403 }));
			await expect.poll(() => sessionStorage.getItem('workspace-navigation')).toBeNull();
			await expect.element(members).not.toBeInTheDocument();
			await expect.element(screen.getByRole('button', { name: /Account menu/ })).toBeVisible();
		} finally {
			vi.unstubAllGlobals();
		}
	}
);

it('keeps the picker and account actions on an outage, then stops checking on denial', async () => {
	await page.viewport(1440, 900);
	const user = account('operator');
	const workspace = {
		tenantId: first,
		membershipId: memberId,
		name: 'North Studio',
		canManageMembers: true,
		isOwner: true,
		permissions: inventory.grantablePermissions
	};
	rememberWorkspaceSelection(user.id, workspace);
	const request = vi
		.fn()
		.mockResolvedValueOnce(Response.json({ userId: user.id, workspace }))
		.mockResolvedValueOnce(new Response(null, { status: 503 }))
		.mockResolvedValue(new Response(null, { status: 403 }));
	vi.stubGlobal('fetch', request);
	try {
		const screen = await render(Workspace, { user, destinations: sameName });
		const members = screen.getByRole('link', { name: m.workspace_members(), exact: true });
		await expect.element(members).toBeVisible();
		route.params = {};
		await screen.rerender({
			user: { ...user },
			destinations: sameName.map((item) => ({ ...item }))
		});
		await expect.element(members).toBeVisible();
		expect(request).toHaveBeenCalledTimes(1);
		window.dispatchEvent(new Event('focus'));
		await expect.element(members).not.toBeInTheDocument();
		expect(sessionStorage.getItem('workspace-navigation')).not.toBeNull();
		await expect.element(screen.getByRole('button', { name: m.workspace_title() })).toBeVisible();
		window.dispatchEvent(new Event('focus'));
		await expect.poll(() => sessionStorage.getItem('workspace-navigation')).toBeNull();
		window.dispatchEvent(new Event('focus'));
		expect(request).toHaveBeenCalledTimes(3);
	} finally {
		vi.unstubAllGlobals();
	}
});

it.each([
	[320, 'cs', 'lagoon', true, true],
	[768, 'en', 'pine', false, false],
	[1440, 'en', 'iris', true, false],
	[2560, 'cs', 'pine', true, true]
] as const)(
	'workspace access %i %s %s owner=%s dark=%s',
	async (width, locale, palette, isOwner, dark) => {
		await page.viewport(width, 900);
		overwriteGetLocale(() => locale);
		root.dataset.palette = palette;
		root.classList.toggle('dark', dark);
		route.url = new URL('http://localhost/t/' + first);
		route.params = { tenantId: first };
		const workspace = {
			tenantId: first,
			name: 'North Studio',
			membershipId: memberId,
			isOwner,
			canManageMembers: isOwner,
			permissions: isOwner ? inventory.grantablePermissions : ['assistant.use']
		};
		const screen = await render(Workspace, {
			user: account('operator'),
			workspace,
			roles: inventory,
			destinations: sameName
		});
		await expect
			.element(screen.getByRole('heading', { level: 1, name: workspace.name }))
			.toBeVisible();
		await settle();
		expect(content().scrollWidth).toBe(content().clientWidth);
		expect(root.scrollWidth).toBe(width);
		expect(content().textContent.includes(m.workspace_roles_description())).toBe(isOwner);
		expect(content().innerText).not.toContain(account('operator').email);
		expect(content().innerText).not.toContain(memberId);
		await capture('workspace-overview-' + width);
		await screen.getByText(m.workspace_view_access()).click();
		await expect
			.element(screen.getByText(isOwner ? m.workspace_access_owner() : m.workspace_access_member()))
			.toBeVisible();
		await expect
			.element(
				screen.getByText(isOwner ? m.workspace_roles_view() : m.workspace_roles_assistant(), {
					exact: true
				})
			)
			.toBeVisible();
		const form = content().querySelector('form');
		if (isOwner) {
			expect(form).not.toBeNull();
			const data = new FormData(form!);
			expect(data.get('membership')).toBe(memberId);
			expect(data.get('workspace')).toBe(first);
		} else expect(form).toBeNull();
		await checkAccessibility();
		await capture('workspace-access-' + width);
		if (width < 768)
			await screen.getByRole('button', { name: m.shortcuts_toggleSidebar() }).click();
		const trigger = page.getByRole('button', { name: /North Studio.*0000000a/ });
		await capture('workspace-drawer-' + width);
		await trigger.click();
		const menu = page.getByRole('menu');
		await expect.element(menu).toBeVisible();
		for (const destination of sameName) {
			const link = menu.element().querySelector('a[href="/t/' + destination.tenantId + '"]');
			expect(link?.textContent).toContain(destination.tenantId.slice(-8));
			expect(link?.getAttribute('aria-current')).toBe(
				destination.tenantId === first ? 'page' : null
			);
			expect(link?.hasAttribute('data-sveltekit-reload')).toBe(true);
		}
		await capture('workspace-picker-' + width);
		await userEvent.keyboard('{Escape}');
		await expect.element(trigger).toHaveFocus();
	}
);

it.each(['en', 'cs'] as const)(
	'retries an unavailable workspace directory in %s',
	async (locale) => {
		await page.viewport(1440, 900);
		overwriteGetLocale(() => locale);
		const screen = await render(Workspace, { user: account('operator'), destinations: null });
		vi.mocked(refreshAll).mockClear();
		const reload = screen.getByRole('button', {
			name: m.workspace_failed() + ' ' + m.workspace_reload()
		});
		await reload.click();
		expect(refreshAll).toHaveBeenCalledOnce();
	}
);

it.each([
	[320, 'cs'],
	[1440, 'en']
] as const)(
	'combines brand and picker and filters a long list at %i in %s',
	async (width, locale) => {
		await page.viewport(width, 840);
		overwriteGetLocale(() => locale);
		root.classList.toggle('dark', width === 320);
		root.dataset.palette = 'pine';
		const name = m.app_name() + ' · Brno';
		const destinations = [
			{ tenantId: first, name },
			...Array.from({ length: 9 }, (_, i) => ({
				tenantId: '00000000-0000-0000-0000-00000000002' + i,
				name: 'Very long workspace ' + 'x'.repeat(70) + i
			}))
		];
		route.url = new URL('http://localhost/t/' + first);
		route.params = { tenantId: first };
		const workspace = {
			tenantId: first,
			name,
			membershipId: memberId,
			canManageMembers: false,
			isOwner: false,
			permissions: []
		};
		const screen = await render(Workspace, { user: account('member'), workspace, destinations });
		const toggle = screen.getByRole('button', { name: m.shortcuts_toggleSidebar() });
		if (width < 768) await toggle.click();
		const picker = page.getByRole('button', { name: m.workspace_choose() + ' · ' + name });
		await expect.element(picker).toBeVisible();
		expect(picker.element().closest('[data-sidebar="header"]')).not.toBeNull();
		expect(picker.element().textContent).toContain(m.app_name());
		expect(picker.element().textContent).toContain('Brno');
		expect((picker.element() as HTMLElement).querySelector('bdi')?.textContent).toBe('Brno');
		await capture('workspace-header-' + width);
		if (width >= 768) {
			await toggle.click();
			await settle();
			await expect.element(picker).toBeVisible();
			await capture('workspace-header-rail');
		}
		(picker.element() as HTMLElement).focus();
		await userEvent.keyboard('{Enter}');
		const filter = page.getByRole('searchbox', { name: m.workspace_filter() });
		await expect.element(filter).toHaveFocus();
		const dialog = filter.element().closest('[role=dialog]')!;
		expect(dialog.querySelectorAll('a')).toHaveLength(10);
		expect(dialog.scrollWidth).toBeLessThanOrEqual(dialog.clientWidth + 1);
		await filter.fill('bRnO');
		expect(dialog.querySelectorAll('a')).toHaveLength(1);
		const link = dialog.querySelector('a')!;
		expect(link.textContent).toContain(name);
		expect(link.getAttribute('aria-current')).toBe('page');
		expect(link.getAttribute('data-sveltekit-preload-data')).toBe('false');
		await capture('workspace-filter-' + width);
		await userEvent.keyboard('{Tab}');
		await expect.element(link).toHaveFocus();
		await userEvent.keyboard('{Escape}');
		if (width < 768) await expect.element(toggle).toHaveFocus();
		else await expect.element(picker).toHaveFocus();
	}
);

it('opens the selected workspace with keyboard navigation', async () => {
	await page.viewport(1440, 900);
	const screen = await render(Workspace, { user: account('operator'), destinations: sameName });
	const trigger = screen.getByRole('button', { name: m.workspace_title() });
	(trigger.element() as HTMLElement).focus();
	await userEvent.keyboard('{Enter}');
	const menu = page.getByRole('menu');
	await expect.element(menu).toBeVisible();
	const link = menu.element().querySelector('a[href="/t/' + second + '"]')!;
	const select = vi.fn((event: Event) => event.preventDefault());
	link.addEventListener('click', select, { once: true });
	await userEvent.keyboard('{End}{Enter}');
	expect(select).toHaveBeenCalledOnce();
});

async function roleFixture(followWorkspace = false) {
	root.dataset.palette = 'pine';
	route.url = new URL('http://localhost/t/' + first);
	// The global Kit mock is plain JS. Track the fixture's reactive page data when leaving the route.
	route.params = followWorkspace
		? {
				get tenantId() {
					return route.data.workspace?.tenantId;
				}
			}
		: { tenantId: first };
	const workspace = {
		tenantId: first,
		name: 'North Studio',
		membershipId: memberId,
		canManageMembers: true,
		isOwner: true,
		permissions: inventory.grantablePermissions
	};
	const screen = await render(Workspace, {
		user: account('member'),
		workspace,
		roles: inventory,
		destinations: sameName
	});
	return { screen, workspace };
}

it.each([
	[320, 'cs'],
	[1440, 'en']
] as const)('moves a workspace role by keyboard at %i in %s', async (width, locale) => {
	await page.viewport(width, 850);
	overwriteGetLocale(() => locale);
	const { screen } = await roleFixture();
	const anchor = inventory.roles[1]!;
	get.mockImplementation((path: string) =>
		path.endsWith('/placements')
			? Promise.resolve({
					response: new Response(),
					data: {
						revision: inventory.revision,
						options: [
							{
								anchorRoleId: anchor.id,
								anchorRoleName: anchor.name,
								placement: 'Above',
								canPlace: true,
								lockReason: null,
								isCurrent: false,
								respacedRoleCount: 0
							}
						]
					}
				})
			: fixture(path)
	);
	put.mockResolvedValue({ response: new Response(null, { status: 204 }) });
	const move = screen.getByRole('button', {
		name: m.admin_roles_moveRoleNamed({ name: 'Support' })
	});
	(move.element() as HTMLElement).focus();
	await userEvent.keyboard('{Enter}');
	const dialog = page.getByRole('dialog');
	const option = dialog.getByRole('radio');
	await expect.element(option).toBeVisible();
	(option.element() as HTMLElement).focus();
	await userEvent.keyboard(' ');
	const save = dialog.getByRole('button', { name: m.admin_roles_move(), exact: true });
	await expect.element(save).toBeEnabled();
	await settle();
	expect(root.scrollWidth).toBe(width);
	await capture('workspace-placement-' + width);
	await save.click();
	expect(put).toHaveBeenCalledWith(
		'/api/v1/t/{tenantId}/roles/{roleId}/position',
		expect.objectContaining({
			params: { path: { tenantId: first, roleId } },
			body: {
				expectedMembershipId: memberId,
				expectedRevision: inventory.revision,
				placement: 'Above',
				anchorRoleId: anchor.id
			}
		})
	);
	await expect.element(dialog).not.toBeInTheDocument();
});

it.each([
	[320, 'cs'],
	[1440, 'en']
] as const)('explains delegated member and role limits at %i in %s', async (width, locale) => {
	await page.viewport(width, 850);
	root.dataset.palette = 'pine';
	root.classList.toggle('dark', width === 320);
	overwriteGetLocale(() => locale);
	route.url = new URL('http://localhost/t/' + first + '?view=members');
	route.params = { tenantId: first };
	const workspace = {
		tenantId: first,
		membershipId: memberId,
		name: 'North Studio',
		canManageMembers: true,
		isOwner: false,
		permissions: ['workspace.members.manage']
	};
	const target = {
		membershipId: second,
		email: 'a***@e***.com',
		isOwner: false,
		isSuspended: false,
		roleIds: [],
		lockReason: null,
		canGrantRoles: true,
		canManage: true
	};
	const locked = {
		...target,
		membershipId: roleId,
		email: 'b***@e***.com',
		canManage: false,
		canGrantRoles: false,
		lockReason: 'Level' as const
	};
	const roles = {
		...inventory,
		canManage: false,
		grantablePermissions: [],
		roles: [inventory.roles[0]!, { ...inventory.roles[1]!, assignmentLock: 'Grants' as const }]
	};
	const members = {
		tenantId: first,
		membershipId: memberId,
		pageNumber: 1,
		pageSize: 10,
		totalCount: 2,
		items: [target, locked]
	};
	const screen = await render(Workspace, {
		user: account('member'),
		workspace,
		roles,
		members,
		destinations: sameName
	});
	await expect.element(screen.getByText(m.error_workspaceLevelProtected())).toBeVisible();
	expect(content().textContent).not.toContain(m.workspace_transfer_unavailable());
	expect(content().textContent).not.toContain(m.workspace_invites_create());
	await checkAccessibility();
	await screen
		.getByRole('button', { name: m.workspace_members_actions({ member: target.email }) })
		.click();
	await expect
		.element(page.getByRole('menuitem', { name: m.workspace_members_suspend() }))
		.toBeVisible();
	expect(
		page.getByRole('menuitem', { name: m.workspace_members_remove() }).elements()
	).toHaveLength(0);
	await userEvent.keyboard('{Escape}');
	await screen.getByRole('button', { name: m.workspace_members_roles() }).click();
	const dialog = page.getByRole('dialog');
	await expect.element(dialog.getByText(m.error_workspaceGrantsProtected())).toBeVisible();
	await expect.element(dialog.getByRole('checkbox', { name: /Design/ })).toBeDisabled();
	await dialog.getByRole('checkbox', { name: 'Support' }).click();
	await settle();
	expect(root.scrollWidth).toBe(width);
	await capture('workspace-delegation-' + width);
	put.mockResolvedValue({ response: new Response(null, { status: 204 }) });
	await dialog.getByRole('button', { name: m.workspace_members_save() }).click();
	expect(put).toHaveBeenCalledWith(
		'/api/v1/t/{tenantId}/members/{membershipId}/roles',
		expect.objectContaining({
			body: {
				expectedMembershipId: memberId,
				expected: { roleIds: [], isSuspended: false, roleRevision: inventory.revision },
				roleIds: [roleId]
			}
		})
	);
});

it.each([
	[320, 'cs'],
	[1440, 'en']
] as const)('shows a responsive permission editor at %i in %s', async (width, locale) => {
	await page.viewport(width, 850);
	overwriteGetLocale(() => locale);
	const { screen } = await roleFixture();
	await screen
		.getByRole('group', { name: 'Support' })
		.getByRole('button', { name: m.admin_roles_permissionsTitle() })
		.click();
	const dialog = page.getByRole('dialog');
	await expect
		.element(
			dialog.getByRole('heading', { name: m.workspace_roles_group_assistant(), exact: true })
		)
		.toBeVisible();
	await expect
		.element(dialog.getByRole('checkbox', { name: m.workspace_roles_view() }))
		.toBeChecked();
	await settle();
	const bounds = dialog.element().getBoundingClientRect();
	for (const element of dialog.element().querySelectorAll('label, button')) {
		const box = element.getBoundingClientRect();
		expect(box.left).toBeGreaterThanOrEqual(bounds.left);
		expect(box.right).toBeLessThanOrEqual(bounds.right);
	}
	await checkAccessibility();
	await capture('workspace-permission-editor-' + width);
	await userEvent.keyboard('{Escape}');
});

it('keeps same-named roles tied to the selected workspace when switching', async () => {
	const { screen, workspace } = await roleFixture();
	const localMember = '00000000-0000-0000-0000-0000000000ff';
	const role = { ...inventory.roles[0]!, name: 'Admin' };
	const group = screen.getByRole('group', { name: role.name });
	await screen.rerender({ roles: { ...inventory, roles: [role] } });
	await group.getByRole('button', { name: m.workspace_roles_rename() }).click();
	const dialog = page.getByRole('dialog');
	await expect.element(dialog).toBeVisible();
	const local = { ...role, id: inventory.roles[1]!.id };
	route.params = { tenantId: second };
	route.url = new URL('http://localhost/t/' + second);
	await screen.rerender({
		workspace: { ...workspace, tenantId: second, membershipId: localMember },
		roles: { ...inventory, membershipId: localMember, roles: [local] }
	});
	await expect.element(dialog).not.toBeInTheDocument();
	expect(content().textContent).not.toContain(role.id);
	await group.getByRole('button', { name: m.workspace_roles_rename() }).click();
	await dialog.getByRole('textbox').fill('Manager');
	put.mockResolvedValue({ response: new Response(null, { status: 204 }) });
	await dialog.getByRole('button', { name: m.workspace_roles_rename() }).click();
	expect(put).toHaveBeenCalledWith(
		'/api/v1/t/{tenantId}/roles/{roleId}/name',
		expect.objectContaining({
			params: { path: { tenantId: second, roleId: local.id } },
			body: expect.objectContaining({ expectedMembershipId: localMember, name: 'Manager' })
		})
	);
});

it('workspace access keeps role edits bound to the reviewed snapshot', async () => {
	await page.viewport(1440, 900);
	const { screen } = await roleFixture();
	const group = screen.getByRole('group', { name: 'Support' });
	const dialog = page.getByRole('dialog');
	const expected = { revision: 'r1', rank: 0, name: 'Support', permissions: ['roles.view'] };
	const params = { path: { tenantId: first, roleId } };
	const expectedMembershipId = memberId;
	post.mockResolvedValue({ response: new Response(null, { status: 201 }) });
	put.mockResolvedValue({ response: new Response(null, { status: 204 }) });
	await screen.getByRole('button', { name: m.admin_roles_createRole() }).click();
	await dialog.getByRole('textbox').fill(' Research ');
	await dialog.getByRole('checkbox', { name: m.workspace_roles_view() }).click();
	await dialog.getByRole('button', { name: m.admin_roles_createRole() }).click();
	expect(post).toHaveBeenCalledWith(
		'/api/v1/t/{tenantId}/roles',
		expect.objectContaining({
			params: { path: { tenantId: first } },
			body: { expectedMembershipId, name: 'Research', permissions: ['roles.view'] }
		})
	);
	await expect.element(dialog).not.toBeInTheDocument();
	await group.getByRole('button', { name: m.workspace_roles_rename() }).click();
	await dialog.getByRole('textbox').fill('Helpdesk');
	await dialog.getByRole('button', { name: m.workspace_roles_rename() }).click();
	expect(put).toHaveBeenCalledWith(
		'/api/v1/t/{tenantId}/roles/{roleId}/name',
		expect.objectContaining({ params, body: { expectedMembershipId, expected, name: 'Helpdesk' } })
	);
	await expect.element(dialog).not.toBeInTheDocument();
	const permissionsButton = group.getByRole('button', { name: m.admin_roles_permissionsTitle() });
	await permissionsButton.click();
	await dialog.getByRole('checkbox', { name: m.workspace_roles_assistant() }).click();
	await dialog.getByRole('checkbox', { name: m.workspace_roles_premium() }).click();
	await expect
		.element(dialog.getByRole('checkbox', { name: m.workspace_roles_restricted() }))
		.not.toBeChecked();
	await expect
		.element(dialog.getByRole('checkbox', { name: m.workspace_roles_personal_keys() }))
		.not.toBeChecked();
	await expect
		.element(dialog.getByRole('checkbox', { name: m.workspace_roles_history() }))
		.not.toBeChecked();
	await capture('workspace-role-editor');
	await dialog.getByRole('button', { name: m.admin_roles_savePermissions() }).click();
	expect(put).toHaveBeenCalledWith(
		'/api/v1/t/{tenantId}/roles/{roleId}/permissions',
		expect.objectContaining({
			params,
			body: {
				expectedMembershipId,
				expected,
				permissions: ['roles.view', 'assistant.use', 'assistant.premium']
			}
		})
	);
	await expect.element(dialog).not.toBeInTheDocument();
	await expect.element(permissionsButton).toHaveFocus();
	await expect
		.element(
			screen.getByRole('group', { name: 'Design' }).getByRole('button', { name: m.common_delete() })
		)
		.toBeDisabled();
	await group.getByRole('button', { name: m.common_delete() }).click();
	await expect
		.element(
			dialog.getByText(m.workspace_roles_remove({ role: 'Support', workspace: 'North Studio' }))
		)
		.toBeVisible();
	expect(post).toHaveBeenCalledTimes(1);
	post.mockResolvedValue({ response: new Response(null, { status: 204 }) });
	await dialog.getByRole('button', { name: m.admin_roles_deleteRole() }).click();
	expect(post).toHaveBeenCalledWith(
		'/api/v1/t/{tenantId}/roles/{roleId}/delete',
		expect.objectContaining({ params, body: { expectedMembershipId, expected } })
	);
});

it('workspace access drops a pending editor on ownership loss and ignores the late result', async () => {
	await page.viewport(375, 812);
	const { screen, workspace } = await roleFixture();
	const deferred = Promise.withResolvers<{ response: Response }>();
	put.mockReturnValue(deferred.promise);
	vi.mocked(refreshAll).mockClear();
	await screen
		.getByRole('group', { name: 'Support' })
		.getByRole('button', { name: m.workspace_roles_rename() })
		.click();
	const dialog = page.getByRole('dialog');
	await dialog.getByRole('textbox').fill('Other');
	await dialog.getByRole('button', { name: m.workspace_roles_rename() }).click();
	const signal = put.mock.calls[0]![1].signal;
	await screen.rerender({
		workspace: { ...workspace, canManageMembers: false, isOwner: false },
		roles: null
	});
	await expect.element(dialog).not.toBeInTheDocument();
	expect(signal.aborted).toBe(true);
	deferred.resolve({ response: new Response(null, { status: 204 }) });
	await settle();
	expect(refreshAll).not.toHaveBeenCalled();
});

it.each([
	[320, 'cs', true, false],
	[768, 'cs', false, true],
	[1440, 'en', false, false]
] as const)(
	'workspace access offers ownership only after confirmation at %i px',
	async (width, locale, isRecovery, isTransfer) => {
		await page.viewport(width, 900);
		overwriteGetLocale(() => locale);
		root.dataset.palette = 'iris';
		root.classList.toggle('dark', isRecovery);
		const offer = {
			id: roleId,
			tenantId: first,
			name: 'North Studio',
			expiresAt: '2026-04-15T12:00:00Z',
			isRecovery,
			isTransfer
		};
		const screen = await render(Workspace, { user: account('member'), ownerOffers: [offer] });
		await settle();
		expect(root.scrollWidth).toBe(width);
		await checkAccessibility();
		await capture('owner-inbox-' + width);
		const review = screen.getByRole('button', { name: m.workspace_offer_review() });
		await review.click();
		const dialog = page.getByRole('alertdialog');
		await expect.element(dialog.getByText(first)).toBeVisible();
		await expect
			.element(
				dialog.getByText(
					isTransfer
						? m.workspace_offer_transfer_detail()
						: isRecovery
							? m.workspace_offer_recovery_detail()
							: m.workspace_offer_first_detail(),
					{ exact: false }
				)
			)
			.toBeVisible();
		await capture('owner-confirm-' + width);
		await userEvent.keyboard('{Escape}');
		await expect.element(review).toHaveFocus();
		expect(post).not.toHaveBeenCalled();
		vi.mocked(refreshAll).mockClear();
		post.mockResolvedValue({ response: new Response(null, { status: isRecovery ? 404 : 204 }) });
		await review.click();
		await dialog.getByRole('button', { name: m.workspace_offer_accept() }).click();
		await expect.element(dialog).not.toBeInTheDocument();
		expect(post).toHaveBeenCalledExactlyOnceWith(
			'/api/v1/account/workspaces/owner-offers/{offerId}/accept',
			expect.objectContaining({ params: { path: { offerId: roleId } } })
		);
		expect(refreshAll).toHaveBeenCalledOnce();
		await expect.element(review).toBeDisabled();
	}
);

it('workspace access permits a local role reader to see grants without owner controls', async () => {
	await page.viewport(768, 900);
	root.dataset.palette = 'pine';
	route.url = new URL('http://localhost/t/' + first);
	route.params = { tenantId: first };
	const workspace = {
		tenantId: first,
		name: 'North Studio',
		membershipId: memberId,
		canManageMembers: false,
		isOwner: false,
		permissions: ['roles.view']
	};
	const screen = await render(Workspace, {
		user: account('operator'),
		workspace,
		roles: { ...inventory, canManage: false, grantablePermissions: [] }
	});
	await expect.element(screen.getByText('Support', { exact: true })).toBeVisible();
	expect(content().querySelector('form')).toBeNull();
	expect(
		Array.from(content().querySelectorAll('button'), (b) => b.getAttribute('aria-label'))
	).toEqual(
		[m.workspace_id(), m.workspace_membership_id(), m.entity_id_role(), m.entity_id_role()].map(
			(label) => m.entity_id_copy({ label })
		)
	);
	await checkAccessibility();
	expect(content().innerText).not.toContain(workspace.membershipId);
	expect(content().innerText).not.toContain(roleId.slice(-8));
	const details = screen.getByText(m.workspace_technical_details());
	(details.element() as HTMLElement).focus();
	await userEvent.keyboard('{Enter}');
	await expect.element(screen.getByText(workspace.membershipId, { exact: true })).toBeVisible();
	await userEvent.keyboard('{Enter}');
	await expect.element(screen.getByText(m.workspace_roles_sameLevel())).toBeVisible();
	const design = screen.getByRole('article', { name: 'Design' });
	await expect.element(design.getByText(m.workspace_roles_memberCount({ count: 3 }))).toBeVisible();
	await expect
		.element(design.getByText(m.workspace_roles_permissionCount({ count: 2 })))
		.toBeVisible();
	await design.getByText(m.workspace_roles_inspect(), { exact: false }).click();
	await expect.element(design.getByText(m.workspace_roles_assistant())).toBeVisible();
	expect(design.element().querySelector('[role=checkbox]')).toBeNull();
	await capture('workspace-role-reader');
});

it('workspace access keeps a pending save open across Escape so a validation error can be corrected', async () => {
	await page.viewport(1440, 900);
	const { screen } = await roleFixture();
	const deferred = Promise.withResolvers<{ response: Response; error: { code: string } }>();
	put.mockReturnValue(deferred.promise);
	const rename = screen
		.getByRole('group', { name: 'Support' })
		.getByRole('button', { name: m.workspace_roles_rename() });
	await rename.click();
	const dialog = page.getByRole('dialog');
	await dialog.getByRole('textbox').fill('Design');
	await dialog.getByRole('button', { name: m.workspace_roles_rename() }).click();
	await userEvent.keyboard('{Escape}');
	await expect.element(dialog).toBeVisible();
	deferred.resolve({
		response: new Response(null, { status: 409 }),
		error: { code: 'roles_role_name_taken' }
	});
	await expect.element(dialog.getByRole('textbox')).toBeEnabled();
	await userEvent.keyboard('{Escape}');
	await expect.element(dialog).not.toBeInTheDocument();
	await rename.click();
	await expect.element(dialog.getByRole('textbox')).toHaveValue('Support');
});

it.each([
	[320, 'cs'],
	[1440, 'en']
] as const)('workspace access manages only ordinary members at %i in %s', async (width, locale) => {
	await page.viewport(width, 900);
	overwriteGetLocale(() => locale);
	root.dataset.palette = 'pine';
	root.classList.toggle('dark', width === 320);
	route.url = new URL('http://localhost/t/' + first + '?view=members');
	route.params = { tenantId: first };
	const workspace = {
		tenantId: first,
		name: 'North Studio',
		membershipId: memberId,
		canManageMembers: true,
		isOwner: true,
		permissions: inventory.grantablePermissions
	};
	const target = {
		membershipId: '00000000-0000-0000-0000-000000000022',
		email: 'r***@e***.com',
		isOwner: false,
		isSuspended: false,
		roleIds: [roleId],
		lockReason: null,
		canGrantRoles: true,
		canManage: true
	};
	const paused = {
		...target,
		membershipId: '00000000-0000-0000-0000-000000000023',
		email: 'r***@e***.com',
		isSuspended: true,
		roleIds: []
	};
	const members = {
		tenantId: first,
		membershipId: memberId,
		totalCount: 4,
		pageNumber: 1,
		pageSize: 10,
		items: [
			{
				...target,
				membershipId: memberId,
				email: 'ada@example.com',
				isOwner: true,
				roleIds: [],
				lockReason: null,
				canGrantRoles: false,
				canManage: false
			},
			target,
			paused,
			{ ...target, membershipId: second, email: null, lockReason: null, canGrantRoles: false }
		]
	};
	const screen = await render(Workspace, {
		user: account('member'),
		workspace,
		roles: inventory,
		members,
		destinations: sameName
	});
	const group = screen.getByRole('group', {
		name: target.email + ' · ' + target.membershipId.slice(-8)
	});
	const dialog = page.getByRole('dialog');
	const actions = group.getByRole('button', {
		name: m.workspace_members_actions({
			member: target.email + ' · ' + target.membershipId.slice(-8)
		})
	});
	const remove = page.getByRole('menuitem', { name: m.workspace_members_remove() });
	await settle();
	expect(root.scrollWidth).toBe(width);
	expect(content().scrollWidth).toBe(content().clientWidth);
	expect(screen.getByRole('group', { name: 'ada@example.com' }).elements()).toHaveLength(0);
	await checkAccessibility();
	await capture('workspace-members-' + width);
	const disclosure = group.element().closest('li')!.querySelector('summary')!;
	expect(disclosure.textContent).not.toContain(target.membershipId);
	disclosure.click();
	const write = vi.spyOn(navigator.clipboard, 'writeText').mockResolvedValue(undefined);
	try {
		await screen
			.getByRole('button', { name: m.entity_id_copy({ label: m.entity_id_membership() }) })
			.click();
		expect(write).toHaveBeenCalledExactlyOnceWith(target.membershipId);
	} finally {
		write.mockRestore();
	}
	disclosure.click();
	const unverified = screen.getByRole('group', {
		name: m.workspace_member_unavailable() + ' · ' + second.slice(-8),
		exact: true
	});
	await unverified.getByRole('button', { name: m.workspace_members_roles() }).click();
	await expect.element(dialog.getByText(m.workspace_members_unverified())).toBeVisible();
	await expect.element(dialog.getByRole('checkbox', { name: 'Design' })).toBeDisabled();
	await dialog.getByRole('checkbox', { name: 'Support' }).click();
	await expect
		.element(dialog.getByRole('button', { name: m.workspace_members_save() }))
		.toBeEnabled();
	await userEvent.keyboard('{Escape}');
	await actions.click();
	await remove.click();
	await expect
		.element(
			dialog.getByText(
				m.workspace_members_remove_hint({
					member: target.email,
					workspace: workspace.name
				})
			)
		)
		.toBeVisible();
	await expect.element(dialog.getByText(target.membershipId, { exact: true })).toBeVisible();
	await capture('workspace-remove-' + width);
	await userEvent.keyboard('{Escape}');
	await expect.element(actions).toHaveFocus();
	expect(post).not.toHaveBeenCalled();
	put.mockResolvedValue({ response: new Response(null, { status: 204 }) });
	post.mockResolvedValue({ response: new Response(null, { status: 204 }) });
	const params = { path: { tenantId: first, membershipId: target.membershipId } };
	const body = {
		expectedMembershipId: memberId,
		expected: { roleRevision: 'r1', roleIds: [roleId], isSuspended: false }
	};
	await group.getByRole('button', { name: m.workspace_members_roles() }).click();
	await expect
		.element(dialog.getByRole('button', { name: m.workspace_members_save() }))
		.toBeDisabled();
	await dialog.getByRole('checkbox', { name: 'Support' }).click();
	await dialog.getByRole('button', { name: m.workspace_members_save() }).click();
	expect(put).toHaveBeenCalledWith(
		'/api/v1/t/{tenantId}/members/{membershipId}/roles',
		expect.objectContaining({ params, body: { ...body, roleIds: [] } })
	);
	await expect.element(dialog).not.toBeInTheDocument();
	await actions.click();
	await page.getByRole('menuitem', { name: m.workspace_members_suspend() }).click();
	await dialog.getByRole('button', { name: m.workspace_members_suspend() }).click();
	expect(put).toHaveBeenCalledWith(
		'/api/v1/t/{tenantId}/members/{membershipId}/suspension',
		expect.objectContaining({ params, body: { ...body, suspended: true } })
	);
	await expect.element(dialog).not.toBeInTheDocument();
	await screen
		.getByRole('button', {
			name: m.workspace_members_actions({
				member: paused.email + ' · ' + paused.membershipId.slice(-8)
			})
		})
		.click();
	await page.getByRole('menuitem', { name: m.workspace_members_resume() }).click();
	await dialog.getByRole('button', { name: m.workspace_members_resume() }).click();
	expect(put).toHaveBeenCalledWith(
		'/api/v1/t/{tenantId}/members/{membershipId}/suspension',
		expect.objectContaining({
			params: { path: { tenantId: first, membershipId: paused.membershipId } },
			body: {
				...body,
				expected: { roleRevision: 'r1', roleIds: [], isSuspended: true },
				suspended: false
			}
		})
	);
	await expect.element(dialog).not.toBeInTheDocument();
	await actions.click();
	await remove.click();
	await dialog.getByRole('button', { name: m.workspace_members_remove() }).click();
	expect(post).toHaveBeenCalledWith(
		'/api/v1/t/{tenantId}/members/{membershipId}/remove',
		expect.objectContaining({ params, body })
	);
});

it.each([
	[320, 'cs'],
	[1440, 'en']
] as const)('workspace access platform directory at %i in %s', async (width, locale) => {
	await page.viewport(width, 900);
	overwriteGetLocale(() => locale);
	root.dataset.palette = 'lagoon';
	root.classList.toggle('dark', width === 320);
	route.url = new URL('http://localhost/admin/workspaces');
	const user = account('operator');
	user.permissions.push('workspaces.manage', 'platform.users.view_pii');
	const catalog = {
		multiple: true,
		totalCount: 2,
		items: [
			{ id: first, name: 'North Studio', status: 'Active', offerId: null, offerExpiresAt: null },
			{
				id: second,
				name: 'South Studio',
				status: 'Pending',
				offerId: roleId,
				offerExpiresAt: '2026-04-15T20:00:00Z'
			}
		]
	};
	const restricted = {
		...user,
		permissions: user.permissions.filter((p) => p !== 'platform.users.view_pii')
	};
	const screen = await render(Workspace, { user: restricted, catalog, destinations: sameName });
	expect(
		screen.getByRole('button', { name: m.workspace_catalog_create() }).elements()
	).toHaveLength(0);
	expect(
		screen.getByRole('button', { name: m.workspace_catalog_recover() }).elements()
	).toHaveLength(0);
	await screen.rerender({ user });
	await screen.getByRole('button', { name: m.workspace_catalog_create() }).click();
	await expect.element(page.getByRole('dialog')).toBeVisible();
	await screen.rerender({
		user: { ...user, permissions: user.permissions.filter((p) => p !== 'platform.users.view') }
	});
	await expect.element(page.getByRole('dialog')).not.toBeInTheDocument();
	await screen.rerender({ user });
	await expect.element(page.getByRole('dialog')).not.toBeInTheDocument();
	const openWorkspace = screen.getByRole('link', { name: m.workspace_catalog_open() });
	await expect.element(openWorkspace).toHaveAttribute('href', '/t/' + first);
	await expect.element(openWorkspace).toHaveAttribute('data-sveltekit-reload');
	await screen.rerender({ destinations: sameName.slice(1) });
	await expect.element(openWorkspace).not.toBeInTheDocument();
	await screen.rerender({ destinations: sameName.slice(0, 1) });
	await settle();
	expect(root.scrollWidth).toBe(width);
	expect(content().scrollWidth).toBe(content().clientWidth);
	await checkAccessibility();
	await capture('workspace-catalog-' + width);
	const open = screen.getByRole('button', { name: m.workspace_catalog_create() });
	const dialog = page.getByRole('dialog');
	await open.click();
	await dialog.getByRole('textbox').fill(' West Studio ');
	const create = dialog.getByRole('button', { name: m.workspace_catalog_create() });
	await expect.element(create).toBeDisabled();
	get.mockResolvedValueOnce({
		data: { items: [user], pageNumber: 1, totalPages: 2 },
		response: new Response()
	});
	get.mockResolvedValueOnce({
		data: {
			items: [
				user,
				{ id: second, email: 'r***@e***.com', emailConfirmed: true, isLockedOut: false },
				{ id: memberId, email: 'r***@e***.com', emailConfirmed: true, isLockedOut: false },
				{ id: roleId, email: 'locked@example.com', emailConfirmed: true, isLockedOut: true }
			]
		},
		response: new Response()
	});
	await dialog.getByRole('searchbox').fill('robin');
	await dialog.getByRole('button', { name: m.workspace_catalog_find() }).click();
	await expect.element(dialog.getByText(m.workspace_catalog_filtered())).toBeVisible();
	await dialog.getByRole('button', { name: m.admin_pagination_nextPage() }).click();
	expect(get).toHaveBeenLastCalledWith(
		'/api/v1/admin/users',
		expect.objectContaining({ params: { query: { search: 'robin', pageNumber: 2, pageSize: 10 } } })
	);
	await expect.element(dialog.getByRole('button', { name: new RegExp(second) })).toBeVisible();
	await dialog.getByRole('button', { name: new RegExp(memberId) }).click();
	await expect.element(dialog.getByText(memberId, { exact: true })).toBeVisible();
	await expect.element(create).toBeEnabled();
	expect(post).not.toHaveBeenCalled();
	await capture('workspace-nomination-' + width);
	post.mockResolvedValueOnce({ response: new Response(null, { status: 201 }) });
	await create.click();
	expect(post).toHaveBeenCalledWith(
		'/api/v1/admin/workspaces',
		expect.objectContaining({ body: { name: 'West Studio', nomineeUserId: memberId } })
	);
	await expect.element(dialog).not.toBeInTheDocument();
	await expect.element(open).toHaveFocus();
	const cancel = screen.getByRole('button', { name: m.workspace_catalog_withdraw() });
	await cancel.click();
	await expect.element(dialog.getByText('South Studio')).toBeVisible();
	await userEvent.keyboard('{Escape}');
	await expect.element(cancel).toHaveFocus();
	expect(post).toHaveBeenCalledTimes(1);
	await cancel.click();
	post.mockResolvedValueOnce({ response: new Response(null, { status: 204 }) });
	await dialog.getByRole('button', { name: m.workspace_catalog_withdraw() }).click();
	expect(post).toHaveBeenCalledWith(
		'/api/v1/admin/workspaces/{id}/owner-offers/cancel',
		expect.objectContaining({ params: { path: { id: second } }, body: { expectedOfferId: roleId } })
	);
});

it('workspace access keeps single mode closed to creation and binds reissue to the displayed offer', async () => {
	await page.viewport(768, 900);
	route.url = new URL('http://localhost/admin/workspaces');
	const user = account('operator');
	user.permissions.push('workspaces.manage', 'platform.users.view_pii');
	const catalog = {
		multiple: false,
		totalCount: 1,
		items: [
			{
				id: first,
				name: 'North Studio',
				status: 'Suspended',
				offerId: roleId,
				offerExpiresAt: '2026-04-10T12:00:00Z'
			}
		]
	};
	const screen = await render(Workspace, { user, catalog });
	expect(
		screen.getByRole('button', { name: m.workspace_catalog_create() }).elements()
	).toHaveLength(0);
	await screen.getByRole('button', { name: m.workspace_catalog_replace() }).click();
	const dialog = page.getByRole('dialog');
	await expect
		.element(dialog.getByText(m.workspace_catalog_recovery_hint(), { exact: false }))
		.toBeVisible();
	get.mockResolvedValueOnce({
		data: {
			items: [
				user,
				{ id: memberId, email: 'robin@example.com', emailConfirmed: true, isLockedOut: false },
				{ id: roleId, email: 'locked@example.com', emailConfirmed: true, isLockedOut: true }
			]
		},
		response: new Response()
	});
	await dialog.getByRole('searchbox').fill('robin');
	await dialog.getByRole('button', { name: m.workspace_catalog_find() }).click();
	await expect.element(dialog.getByRole('button', { name: 'robin@example.com' })).toBeVisible();
	expect(dialog.getByRole('button', { name: 'locked@example.com' }).elements()).toHaveLength(0);
	expect(dialog.getByRole('button', { name: user.email }).elements()).toHaveLength(0);
	await dialog.getByRole('button', { name: 'robin@example.com' }).click();
	const confirm = dialog.getByRole('button', { name: m.workspace_catalog_replace() });
	post.mockResolvedValueOnce({
		response: new Response(null, { status: 409 }),
		error: { code: 'workspace_offer_changed' }
	});
	vi.mocked(refreshAll).mockClear();
	await confirm.click();
	expect(post).toHaveBeenCalledExactlyOnceWith(
		'/api/v1/admin/workspaces/{id}/owner-offers',
		expect.objectContaining({
			params: { path: { id: first } },
			body: { nomineeUserId: memberId, expectedOfferId: roleId }
		})
	);
	await expect.element(dialog).not.toBeInTheDocument();
	expect(refreshAll).toHaveBeenCalledOnce();
});

it.each([
	[320, 'cs', 'Active'],
	[1440, 'en', 'Suspended']
] as const)(
	'workspace access confirms a lifecycle decision at %i in %s for %s',
	async (width, locale, status) => {
		await page.viewport(width, 900);
		overwriteGetLocale(() => locale);
		root.dataset.palette = 'pine';
		root.classList.toggle('dark', width === 320);
		route.url = new URL('http://localhost/admin/workspaces');
		const user = account('operator');
		user.permissions.push('workspaces.manage');
		const name = 'North Studio';
		const catalog = {
			multiple: false,
			totalCount: 1,
			items: [{ id: first, name, status, offerId: null, offerExpiresAt: null }]
		};
		const screen = await render(Workspace, { user, catalog });
		await settle();
		const suspend = status === 'Active';
		const label = suspend ? m.workspace_catalog_suspend() : m.workspace_catalog_resume();
		const trigger = screen.getByRole('button', { name: label, exact: true });
		await trigger.click();
		const dialog = page.getByRole('alertdialog');
		await expect.element(dialog.getByText(first)).toBeVisible();
		await expect
			.element(
				dialog.getByText(
					suspend
						? m.workspace_catalog_suspend_title({ name })
						: m.workspace_catalog_resume_title({ name })
				)
			)
			.toBeVisible();
		await capture('workspace-status-' + width);
		await userEvent.keyboard('{Escape}');
		await expect.element(trigger).toHaveFocus();
		expect(post).not.toHaveBeenCalled();
		vi.mocked(refreshAll).mockClear();
		post.mockResolvedValueOnce({ response: new Response(null, { status: 204 }) });
		await trigger.click();
		await dialog.getByRole('button', { name: label, exact: true }).click();
		await expect.element(dialog).not.toBeInTheDocument();
		expect(post).toHaveBeenCalledExactlyOnceWith(
			suspend ? '/api/v1/admin/workspaces/{id}/suspend' : '/api/v1/admin/workspaces/{id}/resume',
			expect.objectContaining({ params: { path: { id: first } } })
		);
		expect(refreshAll).toHaveBeenCalledOnce();
	}
);

it.each([
	[320, 'cs', null],
	[1440, 'en', roleId]
] as const)(
	'workspace access reviews a membership invitation at %i in %s',
	async (width, locale, role) => {
		await page.viewport(width, 900);
		overwriteGetLocale(() => locale);
		root.dataset.palette = 'iris';
		root.classList.toggle('dark', width === 320);
		const invitation = {
			id: memberId,
			tenantId: first,
			workspaceName: 'North Studio',
			roleId: role,
			roleName: role ? 'Support' : null,
			expiresAt: '2026-04-15T12:00:00Z'
		};
		const screen = await render(Workspace, { user: account('member'), invitations: [invitation] });
		await settle();
		expect(root.scrollWidth).toBe(width);
		await checkAccessibility();
		const trigger = screen.getByRole('button', { name: m.workspace_offer_review() });
		await trigger.click();
		const dialog = page.getByRole('alertdialog');
		await expect.element(dialog.getByText(first)).toBeVisible();
		await expect
			.element(
				dialog.getByText(
					m.workspace_invite_detail({
						role: invitation.roleName ?? m.workspace_members_no_roles()
					}),
					{ exact: false }
				)
			)
			.toBeVisible();
		expect(
			dialog.getByRole('button', { name: m.workspace_offer_accept() }).elements()
		).toHaveLength(0);
		await capture('workspace-join-' + width);
		await userEvent.keyboard('{Escape}');
		await expect.element(trigger).toHaveFocus();
		expect(post).not.toHaveBeenCalled();
		vi.mocked(refreshAll).mockClear();
		post.mockResolvedValueOnce({ response: new Response(null, { status: 204 }) });
		await trigger.click();
		await dialog.getByRole('button', { name: m.workspace_invite_accept() }).click();
		await expect.element(dialog).not.toBeInTheDocument();
		expect(post).toHaveBeenCalledExactlyOnceWith(
			'/api/v1/account/workspaces/invitations/{invitationId}/accept',
			expect.objectContaining({
				params: { path: { invitationId: memberId } },
				body: { expectedWorkspaceId: first, expectedRoleId: role }
			})
		);
		expect(refreshAll).toHaveBeenCalledOnce();
	}
);

it.each([
	[320, 'cs'],
	[1440, 'en']
] as const)(
	'workspace access binds owner decisions to the reviewed invitation and offer at %i in %s',
	async (width, locale) => {
		await page.viewport(width, 900);
		overwriteGetLocale(() => locale);
		root.dataset.palette = 'pine';
		root.classList.toggle('dark', width === 320);
		route.url = new URL('http://localhost/t/' + first + '?view=members');
		route.params = { tenantId: first };
		const scope = { tenantId: first, membershipId: memberId };
		const workspace = {
			...scope,
			name: 'North Studio',
			canManageMembers: true,
			isOwner: true,
			permissions: inventory.grantablePermissions
		};
		const target = {
			membershipId: '00000000-0000-0000-0000-000000000022',
			email: 'r***@e***.com',
			isSuspended: false,
			isOwner: false,
			roleIds: [roleId],
			lockReason: null,
			canGrantRoles: true,
			canManage: true
		};
		const members = { ...scope, pageSize: 10, pageNumber: 1, totalCount: 1, items: [target] };
		const expiresAt = '2030-07-14T14:00:00Z';
		const invitation = {
			id: second,
			email: 'alex@example.com',
			roleId,
			roleName: 'Support',
			expiresAt
		};
		const transfer = {
			id: roleId,
			recipientMembershipId: target.membershipId,
			expiresAt,
			canWithdraw: true,
			canReplace: true
		};
		const screen = await render(Workspace, {
			user: account('member'),
			workspace,
			roles: inventory,
			members,
			pendingInvitations: [invitation],
			destinations: sameName
		});
		const params = { path: { tenantId: first } };
		const expectedMembershipId = memberId;
		const created = { response: new Response(null, { status: 201 }) };
		const removed = { response: new Response(null, { status: 204 }) };
		await expect
			.element(screen.getByText(m.workspace_invites({ workspace: workspace.name })))
			.toBeVisible();
		const submit = screen.getByRole('button', { name: m.workspace_invites_create() });
		await expect.element(submit).toBeDisabled();
		const input = screen.getByRole('textbox', { name: m.profile_personalInfo_email() });
		await input.fill('lee@example.com');
		await screen.getByRole('combobox').click();
		await page.getByRole('option', { name: 'Support' }).click();
		post.mockResolvedValueOnce(created);
		await submit.click();
		expect(post).toHaveBeenCalledWith(
			'/api/v1/t/{tenantId}/invitations',
			expect.objectContaining({
				params,
				body: { email: 'lee@example.com', expectedMembershipId, roleId, roleRevision: 'r1' }
			})
		);
		await expect.element(input).toHaveValue('');
		await screen.getByRole('button', { name: m.workspace_invites_revoke() }).click();
		const confirm = page.getByRole('alertdialog');
		await expect
			.element(
				confirm.getByText(
					m.workspace_invites_confirm({ workspace: workspace.name, email: invitation.email })
				)
			)
			.toBeVisible();
		expect(post).toHaveBeenCalledOnce();
		post.mockResolvedValueOnce(removed);
		await confirm.getByRole('button', { name: m.workspace_invites_revoke() }).click();
		expect(post).toHaveBeenCalledWith(
			'/api/v1/t/{tenantId}/invitations/{invitationId}/revoke',
			expect.objectContaining({
				params: { path: { tenantId: first, invitationId: second } },
				body: { expectedMembershipId }
			})
		);
		await expect.element(confirm).not.toBeInTheDocument();
		const trigger = screen.getByRole('button', {
			name: m.workspace_members_actions({ member: target.email })
		});
		(trigger.element() as HTMLElement).focus();
		await userEvent.keyboard('{Enter}');
		await expect
			.element(page.getByRole('menuitem', { name: m.workspace_transfer_action() }))
			.toBeVisible();
		await userEvent.keyboard('{Home}{ArrowDown}{Enter}');
		const dialog = page.getByRole('dialog');
		await expect
			.element(
				dialog.getByText(
					m.workspace_transfer_warning({
						member: target.email,
						workspace: workspace.name
					})
				)
			)
			.toBeVisible();
		await checkAccessibility();
		await expect.element(dialog.getByText(target.membershipId, { exact: true })).toBeVisible();
		await capture('workspace-transfer-' + width);
		await userEvent.keyboard('{Escape}');
		await expect.element(trigger).toHaveFocus();
		expect(post).toHaveBeenCalledTimes(2);
		post.mockResolvedValueOnce(created);
		await trigger.click();
		await page.getByRole('menuitem', { name: m.workspace_transfer_action() }).click();
		await dialog.getByRole('button', { name: m.workspace_transfer_action() }).click();
		const offerBody = {
			expectedMembershipId,
			recipientMembershipId: target.membershipId,
			expectedOfferId: null
		};
		expect(post).toHaveBeenCalledWith(
			'/api/v1/t/{tenantId}/ownership-transfers',
			expect.objectContaining({ params, body: offerBody })
		);
		await expect.element(dialog).not.toBeInTheDocument();
		await screen.rerender({ transferReview: { ...scope, transfer } });
		await settle();
		expect(content().scrollWidth).toBe(content().clientWidth);
		await capture('workspace-invites-' + width);
		await trigger.click();
		await page.getByRole('menuitem', { name: m.workspace_transfer_replace() }).click();
		await expect
			.element(
				dialog.getByText(
					m.workspace_transfer_replaces({ member: target.email + ' · ' + target.membershipId })
				)
			)
			.toBeVisible();
		await screen.rerender({ transferReview: { ...scope, transfer: { ...transfer, id: second } } });
		post.mockResolvedValueOnce(created);
		await dialog.getByRole('button', { name: m.workspace_transfer_replace() }).click();
		expect(post).toHaveBeenLastCalledWith(
			'/api/v1/t/{tenantId}/ownership-transfers',
			expect.objectContaining({ params, body: { ...offerBody, expectedOfferId: roleId } })
		);
		await expect.element(dialog).not.toBeInTheDocument();
		post.mockResolvedValueOnce(removed);
		await screen.getByRole('button', { name: m.workspace_transfer_withdraw() }).click();
		expect(post).toHaveBeenLastCalledWith(
			'/api/v1/t/{tenantId}/ownership-transfers/{offerId}/withdraw',
			expect.objectContaining({
				params: { path: { tenantId: first, offerId: second } },
				body: { expectedMembershipId }
			})
		);
		await screen.rerender({
			transferReview: { ...scope, transfer: { ...transfer, canReplace: false, canWithdraw: false } }
		});
		await expect
			.element(screen.getByRole('button', { name: m.workspace_transfer_withdraw() }))
			.not.toBeInTheDocument();
		await trigger.click();
		await expect.element(page.getByRole('menu')).toBeVisible();
		await expect
			.element(page.getByRole('menuitem', { name: m.workspace_transfer_replace() }))
			.not.toBeInTheDocument();
		await userEvent.keyboard('{Escape}');
		await screen.rerender({ transferReview: null, pendingInvitations: null });
		await trigger.click();
		await expect.element(page.getByRole('menu')).toBeVisible();
		await expect
			.element(page.getByRole('menuitem', { name: m.workspace_transfer_action() }))
			.not.toBeInTheDocument();
		await userEvent.keyboard('{Escape}');
		await expect.element(submit).not.toBeInTheDocument();
	}
);

it.each([
	[1440, 'en', 'pine', false],
	[320, 'cs', 'lagoon', true]
] as const)('workspace access assistant policy %i %s', async (width, locale, palette, dark) => {
	await page.viewport(width, 900);
	overwriteGetLocale(() => locale);
	root.dataset.palette = palette;
	root.classList.toggle('dark', dark);
	route.url = new URL('http://localhost/t/' + first + '?view=assistant');
	route.params = { tenantId: first };
	const workspace = {
		tenantId: first,
		name: 'North Studio',
		membershipId: memberId,
		canManageMembers: true,
		isOwner: true,
		permissions: inventory.grantablePermissions
	};
	const assistantPolicy = {
		membershipId: memberId,
		revision: roleId,
		isEnabled: true,
		personalKeysEnabled: false,
		historyEnabled: true,
		deploymentHistoryEnabled: width === 1440,
		workspaceCeiling: 250,
		memberCeiling: 20,
		workspaceLimit: null,
		memberLimit: 20
	};
	const screen = await render(Workspace, {
		user: account('operator'),
		workspace,
		assistantPolicy,
		destinations: sameName
	});
	await settle();
	expect(root.scrollWidth).toBe(width);
	expect(content().scrollWidth).toBe(content().clientWidth);
	await checkAccessibility();
	await expect
		.element(
			screen.getByText(
				assistantPolicy.deploymentHistoryEnabled
					? m.workspace_history_enabled()
					: m.workspace_history_deployment()
			)
		)
		.toBeVisible();
	await expect
		.element(screen.getByRole('switch', { name: m.workspace_policy_history() }))
		.toBeChecked();
	await capture('workspace-policy-' + width);
	const save = screen.getByRole('button', { name: m.workspace_policy_save() });
	await expect.element(save).toBeDisabled();
	await screen.getByRole('switch', { name: m.workspace_policy_personal() }).click();
	const limit = screen.getByLabelText(m.workspace_policy_workspace());
	await limit.fill('400');
	await expect
		.element(screen.getByText(m.workspace_policy_effective({ total: 250, member: 20 })))
		.toBeVisible();
	const toggle = screen.getByRole('switch', { name: m.workspace_policy_enabled() });
	await toggle.click();
	await expect.element(screen.getByText(m.workspace_policy_disabled())).toBeVisible();
	await toggle.click();
	await limit.fill('1000001');
	await expect.element(save).toBeDisabled();
	await expect.element(limit).toHaveAttribute('aria-invalid', 'true');
	await limit.fill('0');
	await expect.element(screen.getByText(m.workspace_policy_blocked())).toBeVisible();
	await screen.getByLabelText(m.workspace_policy_member()).fill('');
	put.mockResolvedValue({ response: new Response(null, { status: 204 }) });
	vi.mocked(refreshAll).mockClear();
	await save.click();
	expect(put).toHaveBeenCalledWith(
		'/api/v1/t/{tenantId}/assistant/policy',
		expect.objectContaining({
			params: { path: { tenantId: first } },
			body: {
				expectedMembershipId: memberId,
				expectedRevision: roleId,
				isEnabled: true,
				personalKeysEnabled: true,
				historyEnabled: true,
				workspaceLimit: 0,
				memberLimit: null
			}
		})
	);
	expect(refreshAll).toHaveBeenCalledOnce();
});

it.each([375, 1440].flatMap((width) => [true, false].map((expanded) => ({ width, expanded }))))(
	'workspace access keeps chat under the local membership at $width expanded=$expanded',
	async ({ width, expanded }) => {
		await page.viewport(width, 900);
		root.dataset.palette = 'pine';
		root.classList.toggle('dark', width === 375);
		const original = route.route;
		route.route = { id: '/(app)/t/[tenantId]' };
		route.url = new URL('http://localhost/t/' + first);
		route.params = { tenantId: first };
		const user = account('member');
		const workspace = {
			tenantId: first,
			name: 'North Studio',
			membershipId: memberId,
			canManageMembers: false,
			isOwner: false,
			permissions: ['assistant.use', 'assistant.history']
		};
		const status = {
			isAvailable: true,
			membershipId: memberId,
			provider: 'Gateway',
			model: 'Atlas',
			models: { Gateway: ['Atlas'] },
			platformKeyRevisions: { Gateway: '00000000-0000-0000-0000-000000000001' },
			personalModels: {},
			usedToday: 2,
			userLimit: 10,
			sharedLimitReached: false,
			historyEnabled: true
		};
		const base = '/api/v1/t/{tenantId}/assistant/';
		let liveMember = memberId;
		get.mockImplementation(async (path: string) => {
			if (path === '/api/v1/t/{tenantId}/authority')
				return { data: workspace, response: new Response() };
			if (path === '/api/users/me') return { data: user, response: new Response() };
			if (path === base + 'status')
				return { data: { ...status, membershipId: liveMember }, response: new Response() };
			if (path === base + 'history/{expectedMembershipId}')
				return { data: { retentionDays: 30, conversations: [] }, response: new Response() };
			return fixture(path);
		});
		if (expanded) {
			route.route = { id: '/(app)/t/[tenantId]/assistant' };
			route.url = new URL('http://localhost/t/' + first + '/assistant');
		}
		const chatId = '00000000-0000-0000-0000-0000000000de';
		post.mockImplementationOnce(async () => ({
			data: { id: chatId, title: '', turnCount: 0, turns: [], updatedAt: new Date().toISOString() },
			response: new Response(null, { status: 201 })
		}));
		let signal: AbortSignal | undefined;
		post.mockImplementationOnce(async (_path: string, init: { signal: AbortSignal }) => {
			signal = init.signal;
			return new Promise((_resolve, reject) =>
				init.signal.addEventListener('abort', () => reject(init.signal.reason), { once: true })
			);
		});
		try {
			const screen = await render(Workspace, {
				user,
				workspace,
				destinations: sameName,
				assistantStatus: status,
				assistantAvailable: true
			});
			if (!expanded) {
				if (width < 768)
					await screen.getByRole('button', { name: m.shortcuts_toggleSidebar() }).click();
				const trigger = page.getByRole('button', { name: m.nav_assistant(), exact: true });
				await trigger.click();
			}
			const panel = screen.getByRole('dialog', { name: m.assistant_help_title() });
			await expect.element(panel).toBeVisible();
			if (!expanded || width < 768)
				await screen.getByRole('button', { name: m.assistant_chat_history() }).click();
			await screen.getByRole('button', { name: 'New saved chat' }).click();
			const params = { path: { tenantId: first, expectedMembershipId: memberId } };
			expect(get).toHaveBeenCalledWith(
				base + 'history/{expectedMembershipId}',
				expect.objectContaining({ params })
			);
			expect(post).toHaveBeenCalledWith(
				base + 'history/{expectedMembershipId}',
				expect.objectContaining({ params })
			);
			if (!expanded) {
				await screen.getByRole('button', { name: m.assistant_help_expand() }).click();
				expect(goto).toHaveBeenCalledWith('/t/' + first + '/assistant');
			}
			await settle();
			await expect
				.element(page.getByRole('dialog').getByText('North Studio · 0000000a'))
				.toBeVisible();
			expect(root.scrollWidth).toBe(width);
			await capture((expanded ? 'workspace-expanded-' : 'workspace-chat-') + width);
			const input = screen.getByLabelText(m.assistant_help_questionLabel());
			await input.fill('Which workspace settings can I change?');
			await userEvent.keyboard('{Enter}');
			await vi.waitFor(() => expect(signal).toBeDefined());
			expect(post).toHaveBeenCalledWith(
				base + 'help',
				expect.objectContaining({
					params: { path: { tenantId: first } },
					body: expect.objectContaining({
						expectedMembershipId: memberId,
						conversationId: chatId,
						model: 'Atlas',
						provider: 'Gateway'
					})
				})
			);
			liveMember = second;
			window.dispatchEvent(new Event('focus'));
			await expect.element(panel).not.toBeInTheDocument();
			expect(signal?.aborted).toBe(true);
			expect(get.mock.calls.some(([path]) => path.startsWith('/api/v1/assistant/'))).toBe(false);
		} finally {
			route.route = original;
		}
	}
);

async function supportScreen() {
	route.url = new URL('http://localhost/admin/workspaces');
	const user = account('operator');
	user.permissions.push('workspaces.manage');
	return render(Workspace, {
		user,
		catalog: {
			multiple: true,
			totalCount: 1,
			items: [
				{ id: first, name: 'North Studio', status: 'Active', offerId: null, offerExpiresAt: null }
			]
		}
	});
}

it.each([
	[320, 'cs'],
	[1440, 'en']
] as const)('workspace access diagnostics at %i in %s', async (width, locale) => {
	await page.viewport(width, 900);
	overwriteGetLocale(() => locale);
	root.dataset.palette = 'lagoon';
	root.classList.toggle('dark', width === 320);
	const screen = await supportScreen();
	const dialog = page.getByRole('dialog');
	const expiresAt = new Date(Date.now() + 900000).toISOString();
	const receipt = { id: roleId, tenantId: first, expiresAt };
	const summary = {
		grantId: roleId,
		tenantId: first,
		expiresAt,
		name: 'North Studio',
		status: 'Active',
		memberCount: 7,
		suspendedMemberCount: 1,
		ownerCount: 1,
		suspendedOwnerCount: 1,
		recoverableOwnerCount: 0
	};
	get.mockResolvedValueOnce({ data: [], response: new Response() });
	const diagnostics = screen.getByRole('button', { name: m.workspace_support_diagnostics() });
	await diagnostics.click();
	const start = dialog.getByRole('button', { name: m.workspace_support_start() });
	await expect.element(start).toBeDisabled();
	await dialog.getByRole('radio', { name: m.workspace_support_recovery() }).click();
	await capture('workspace-support-start-' + width);
	post.mockResolvedValueOnce({ data: receipt, response: new Response(null, { status: 201 }) });
	get.mockResolvedValueOnce({ data: summary, response: new Response() });
	await start.click();
	expect(post).toHaveBeenCalledWith(
		'/api/v1/admin/workspaces/{id}/support',
		expect.objectContaining({ params: { path: { id: first } }, body: { reason: 'OwnerRecovery' } })
	);
	await expect.element(dialog.getByText(m.workspace_support_frozen())).toBeVisible();
	await expect
		.element(dialog.getByText(m.workspace_support_frozen_label(), { exact: true }))
		.toBeVisible();
	expect(dialog.getByText(m.workspace_catalog_active(), { exact: true }).elements()).toHaveLength(
		0
	);
	await settle();
	const content = dialog.element();
	const box = content.getBoundingClientRect();
	for (const child of content.querySelectorAll('button,dt,dd,p,h3')) {
		const bounds = child.getBoundingClientRect();
		expect(bounds.left).toBeGreaterThanOrEqual(box.left);
		expect(bounds.right).toBeLessThanOrEqual(box.right);
	}
	expect(content.scrollWidth - content.clientWidth).toBeLessThanOrEqual(1);
	const { violations } = await axe.run(content);
	expect(
		violations.filter((v) => v.impact === 'critical' || v.impact === 'serious').map((v) => v.id)
	).toEqual([]);
	await capture('workspace-support-' + width);
	// A response for another workspace must never replace the pinned summary.
	get.mockResolvedValueOnce({
		data: { ...summary, tenantId: second, name: 'South Studio' },
		response: new Response()
	});
	await dialog.getByRole('button', { name: m.workspace_support_reload() }).click();
	await expect.element(dialog.getByText(m.workspace_support_failed())).toBeVisible();
	expect(content.textContent).not.toContain('South Studio');
	expect(content.textContent).not.toContain(m.workspace_support_frozen());
	post.mockResolvedValueOnce({ response: new Response(null, { status: 204 }) });
	await dialog.getByRole('button', { name: m.workspace_support_exit() }).click();
	expect(post).toHaveBeenLastCalledWith(
		'/api/v1/account/workspace-support/{grantId}/exit',
		expect.objectContaining({ params: { path: { grantId: roleId } } })
	);
	await expect.element(diagnostics).toHaveFocus();
});

it.each([false, true])(
	'workspace access limits diagnostic viewing to the originating session (canInspect=%s)',
	async (canInspect) => {
		const screen = await supportScreen();
		get.mockResolvedValueOnce({
			data: [
				{
					id: roleId,
					operatorUserId: account('operator').id,
					tenantId: first,
					reason: 'SupportRequest',
					expiresAt: new Date(Date.now() + 60000).toISOString(),
					canInspect
				}
			],
			response: new Response()
		});
		await screen.getByRole('button', { name: m.workspace_support_review() }).click();
		const dialog = page.getByRole('dialog');
		const end = dialog.getByRole('button', { name: m.workspace_support_exit() });
		await expect.element(end).toBeVisible();
		expect(
			dialog.getByRole('button', { name: m.workspace_support_view() }).elements()
		).toHaveLength(canInspect ? 1 : 0);
		if (!canInspect)
			await expect.element(dialog.getByText(m.workspace_support_other_session())).toBeVisible();
		post.mockResolvedValueOnce({ response: new Response(null, { status: 204 }) });
		get.mockResolvedValueOnce({ data: [], response: new Response() });
		await end.click();
		expect(post).toHaveBeenCalledWith(
			'/api/v1/account/workspace-support/{grantId}/exit',
			expect.objectContaining({ params: { path: { grantId: roleId } } })
		);
	}
);

it('workspace access requires confirmation to revoke another operator’s grant and never offers their diagnostics', async () => {
	const screen = await supportScreen();
	const dialog = page.getByRole('dialog');
	get.mockResolvedValueOnce({
		data: [
			{
				id: roleId,
				operatorUserId: memberId,
				tenantId: first,
				reason: 'SupportRequest',
				expiresAt: new Date(Date.now() + 60000).toISOString()
			}
		],
		response: new Response()
	});
	await screen.getByRole('button', { name: m.workspace_support_review() }).click();
	const revoke = dialog.getByRole('button', { name: m.workspace_support_revoke() });
	await revoke.click();
	expect(post).not.toHaveBeenCalled();
	await expect.element(dialog.getByText(m.workspace_support_confirm())).toBeVisible();
	expect(dialog.getByRole('button', { name: m.workspace_support_view() }).elements()).toHaveLength(
		0
	);
	post.mockResolvedValueOnce({ response: new Response(null, { status: 204 }) });
	get.mockResolvedValueOnce({ data: [], response: new Response() });
	await revoke.click();
	expect(post).toHaveBeenCalledWith(
		'/api/v1/admin/workspace-support/{grantId}/revoke',
		expect.objectContaining({ params: { path: { grantId: roleId } } })
	);
	await expect.element(dialog.getByText(m.workspace_support_none())).toBeVisible();
});

it.each([
	[320, 'cs', true],
	[1440, 'en', false]
] as const)('workspace access activity %i %s', async (width, locale, dark) => {
	await page.viewport(width, 900);
	overwriteGetLocale(() => locale);
	root.dataset.palette = 'pine';
	root.classList.toggle('dark', dark);
	route.url = new URL('http://localhost/t/' + first + '?view=audit');
	route.params = { tenantId: first };
	const workspace = {
		tenantId: first,
		name: 'North Studio',
		membershipId: memberId,
		canManageMembers: true,
		isOwner: true,
		permissions: inventory.grantablePermissions
	};
	const event = {
		action: 'workspace_member.suspended',
		occurredAt: '2026-12-26T14:50:00Z',
		actorMembershipId: memberId,
		targetType: 'Membership' as const,
		targetId: second
	};
	const audit = {
		tenantId: first,
		membershipId: memberId,
		pageNumber: 1,
		pageSize: 10,
		totalCount: 3,
		items: [
			event,
			{
				...event,
				action: 'workspace_role.created',
				targetType: 'Role' as const,
				targetId: roleId,
				occurredAt: '2026-12-26T12:50:00Z'
			},
			{
				...event,
				action: 'workspace.owner_accepted',
				targetType: null,
				targetId: null,
				occurredAt: '2026-12-24T11:30:00Z'
			}
		]
	};
	const screen = await render(Workspace, {
		user: account('member'),
		workspace,
		audit,
		destinations: sameName
	});
	await expect
		.element(screen.getByText(m.workspace_audit_workspace_member_suspended()))
		.toBeVisible();
	await settle();
	const filter = content().querySelector(
		'a[href="/t/' + first + '?view=audit&member=' + second + '"]'
	);
	expect(filter).not.toBeNull();
	expect(root.scrollWidth).toBe(width);
	expect(content().scrollWidth).toBe(content().clientWidth);
	await checkAccessibility();
	await capture('workspace-activity-' + width);
	const ids = content().querySelector('summary')!;
	ids.focus();
	await userEvent.keyboard('{Enter}');
	const details = ids.closest('details')!;
	expect(details.open).toBe(true);
	expect(details.textContent).toContain(memberId);
	expect(details.textContent).toContain(second);
	expect(content().scrollWidth).toBe(content().clientWidth);
	await checkAccessibility();
	await capture('workspace-ids-' + width);
	// A newer API may emit a target this frontend does not know yet.
	await screen.rerender({
		audit: {
			...audit,
			items: [{ ...event, targetType: 'FutureTarget' as typeof event.targetType }]
		}
	});
	const fallback = content().querySelector('summary')!;
	fallback.click();
	await expect
		.element(
			screen.getByRole('button', { name: m.entity_id_copy({ label: m.audit_detail_targetId() }) })
		)
		.toBeVisible();
	await screen.rerender({ workspace: { ...workspace, canManageMembers: false, isOwner: false } });
	expect(content().textContent).not.toContain(m.workspace_audit_workspace_member_suspended());
});

it('shows platform operators the invitation path without offering tenant entry', async () => {
	await page.viewport(1440, 900);
	const user = account('operator');
	user.permissions.push('workspaces.manage');
	const screen = await render(Workspace, { user, destinations: [] });
	await screen.getByRole('button', { name: m.workspace_my() }).click();
	await expect
		.element(page.getByRole('menuitem', { name: m.workspace_check_invites() }))
		.toHaveAttribute('href', '/dashboard');
	await expect
		.element(page.getByRole('menuitem', { name: m.nav_workspaceDirectory() }))
		.toHaveAttribute('href', '/admin/workspaces');
	expect(document.querySelector('a[href^="/t/"]')).toBeNull();
	await capture('workspace-operator');
	await userEvent.keyboard('{Escape}');
});

it('drops owner commands and content on a failed membership check', async () => {
	await page.viewport(1440, 900);
	const { screen } = await roleFixture();
	await screen.getByRole('button', { name: m.shortcuts_commandPalette() }).click();
	const dialog = page.getByRole('dialog');
	await expect.element(dialog.getByText(m.workspace_members(), { exact: true })).toBeVisible();
	await capture('workspace-commands');
	vi.mocked(refreshAll).mockClear();
	get.mockResolvedValueOnce({ response: new Response(null, { status: 404 }) });
	window.dispatchEvent(new Event('focus'));
	await expect.element(dialog).not.toBeInTheDocument();
	await expect
		.element(screen.getByRole('heading', { name: m.workspace_unavailable() }))
		.toHaveFocus();
	await expect
		.element(screen.getByRole('link', { name: m.nav_dashboard(), exact: true }))
		.toBeVisible();
	await expect.element(screen.getByRole('button', { name: /Account menu/ })).toBeVisible();
	expect(document.querySelector('form')).toBeNull();
	expect(document.querySelector('a[href^="/t/"]')).toBeNull();
	expect(refreshAll).toHaveBeenCalledOnce();
});

it('switches the rail and palette from owner to limited membership on the same account', async () => {
	await page.viewport(1440, 900);
	const { screen, workspace } = await roleFixture();
	const members = screen.getByRole('link', { name: m.workspace_members(), exact: true });
	await screen.getByRole('button', { name: m.shortcuts_toggleSidebar() }).click();
	await expect.element(members).toHaveAttribute('href', '/t/' + first + '?view=members');
	await capture('workspace-rail');
	route.params = { tenantId: second };
	route.url = new URL('http://localhost/t/' + second + '?view=members');
	await screen.rerender({
		workspace: {
			...workspace,
			tenantId: second,
			membershipId: roleId,
			canManageMembers: false,
			isOwner: false
		},
		roles: null
	});
	await expect.element(members).not.toBeInTheDocument();
	await expect
		.element(screen.getByRole('link', { name: m.workspace_overview() }))
		.toHaveAttribute('aria-current', 'page');
	await screen.getByRole('button', { name: m.shortcuts_commandPalette() }).click();
	const dialog = page.getByRole('dialog');
	await expect.element(dialog.getByText(m.workspace_overview())).toBeVisible();
	expect(dialog.element().textContent).not.toContain(m.workspace_policy_title());
	expect(dialog.element().textContent).not.toContain(m.workspace_members());
	await userEvent.keyboard('{Escape}');
});

it.each([
	[320, 'cs'],
	[1440, 'en']
] as const)(
	'explains ownership changes once in the directory at %i in %s',
	async (width, locale) => {
		await page.viewport(width, 900);
		overwriteGetLocale(() => locale);
		root.dataset.palette = 'pine';
		root.classList.toggle('dark', width === 320);
		route.url = new URL('http://localhost/admin/workspaces');
		const user = account('operator');
		user.permissions.push('workspaces.manage');
		const catalog = {
			multiple: true,
			totalCount: 2,
			items: [
				{
					id: first,
					name: 'North Studio',
					status: 'Active' as const,
					offerId: null,
					offerExpiresAt: null
				},
				{
					id: second,
					name: 'South Studio',
					status: 'Pending' as const,
					offerId: null,
					offerExpiresAt: null
				}
			]
		};
		const screen = await render(Workspace, { user, catalog, destinations: [] });
		const help = screen.getByText(m.workspace_catalog_ownership_help());
		await help.click();
		await expect
			.element(screen.getByText(m.workspace_catalog_ownership_owner_title()))
			.toBeVisible();
		await expect
			.element(screen.getByText(m.workspace_catalog_ownership_recovery_title()))
			.toBeVisible();
		expect(content().querySelector('a[href^="/t/"]')).toBeNull();
		await settle();
		expect(root.scrollWidth).toBe(width);
		expect(content().scrollWidth).toBe(content().clientWidth);
		await checkAccessibility();
		await capture('workspace-ownership-' + width);
		await help.click();
		await expect
			.element(screen.getByText(m.workspace_catalog_ownership_owner_title()))
			.not.toBeVisible();
	}
);

it('does not tell an operator there are no memberships during a failed recheck', async () => {
	await page.viewport(1440, 900);
	const { screen } = await roleFixture();
	const user = account('operator');
	user.permissions.push('workspaces.manage');
	await screen.rerender({ user });
	get.mockResolvedValueOnce({ response: new Response(null, { status: 503 }) });
	window.dispatchEvent(new Event('focus'));
	await expect
		.element(screen.getByRole('heading', { name: m.workspace_unavailable() }))
		.toBeVisible();
	await expect
		.element(
			screen.getByRole('button', { name: m.workspace_failed() + ' ' + m.workspace_reload() })
		)
		.toBeVisible();
	expect(document.querySelector('a[href^="/t/"]')).toBeNull();
});

it('keeps a confirmed empty directory distinct from a failed lookup on a missing workspace', async () => {
	await page.viewport(1440, 900);
	route.url = new URL('http://localhost/t/' + first);
	route.params = { tenantId: first };
	const user = account('operator');
	user.permissions.push('workspaces.manage');
	const screen = await render(Workspace, { user, destinations: [] });
	const retry = screen.getByRole('button', {
		name: m.workspace_failed() + ' ' + m.workspace_reload()
	});
	await expect.element(retry).not.toBeInTheDocument();
	await expect.element(screen.getByRole('button', { name: m.workspace_my() })).toBeVisible();
	await screen.rerender({ destinations: sameName.slice(0, 1) });
	await expect.element(retry).toBeVisible();
	expect(document.querySelector('a[href^="/t/"]')).toBeNull();
});

it.each([
	[320, 'cs'],
	[1440, 'en']
] as const)('keeps workspace references secondary at %i in %s', async (width, locale) => {
	await page.viewport(width, 900);
	overwriteGetLocale(() => locale);
	root.dataset.palette = 'pine';
	root.classList.toggle('dark', width === 320);
	route.url = new URL('http://localhost/admin/workspaces');
	const user = account('operator');
	user.permissions.push('workspaces.manage');
	const item = {
		id: first,
		name: 'North Studio',
		status: 'Active' as const,
		offerId: null,
		offerExpiresAt: null
	};
	const catalog = { multiple: true, totalCount: 1, items: [item] };
	const screen = await render(Workspace, { user, catalog, destinations: [] });
	await settle();
	expect(content().innerText).not.toContain(first.slice(-8));
	await capture('workspace-identifiers-' + width);
	await screen.rerender({
		catalog: { ...catalog, totalCount: 2, items: [item, { ...item, id: second }] }
	});
	const row = screen
		.getByRole('group', { name: item.name + ' · ' + first.slice(-8) })
		.element()
		.closest('li')!;
	expect(row.innerText).toContain(first.slice(-8));
	const summary = row.querySelector('summary')!;
	summary.focus();
	await userEvent.keyboard('{Enter}');
	expect(row.innerText).toContain(first);
	expect(row.innerText.split(first.slice(-8))).toHaveLength(2);
	await expect
		.element(screen.getByRole('button', { name: m.entity_id_copy({ label: m.workspace_id() }) }))
		.toBeVisible();
	expect(root.scrollWidth).toBe(width);
	await checkAccessibility();
});
