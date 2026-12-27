import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { page as browserPage, userEvent } from 'vitest/browser';
import { goto, refreshAll } from '$app/navigation';
import { page } from '$app/state';
import { MOCK_USER } from '../../../../test-utils';
import { EMPTY_AUDIT_LOG_FILTERS, type AuditLogFilters } from '#lib/utils/audit-log.ts';
import Page from './+page.svelte';

const ACTOR = '3f2504e0-4f89-11d3-9a0c-0305e82c3301';

function renderPage(filters: AuditLogFilters, search: string, pageNumber = 1) {
	page.url = new URL(`http://localhost/admin/audit${search}`);
	const data = {
		user: { ...MOCK_USER, roles: [...MOCK_USER.roles], permissions: ['audit.view'] },
		events: {
			items: [],
			totalCount: 60,
			pageNumber,
			pageSize: 20,
			totalPages: 3,
			hasPreviousPage: pageNumber > 1,
			hasNextPage: pageNumber < 3
		},
		filters
	};
	return render(Page, { data } as never);
}

describe('admin audit page URL state', () => {
	beforeEach(() => {
		vi.mocked(goto).mockClear();
	});

	it('puts applied filters in the URL, drops the page and adds a history entry', async () => {
		const screen = await renderPage(
			{ ...EMPTY_AUDIT_LOG_FILTERS, action: 'Logout' },
			'?action=Logout&page=2',
			2
		);

		await screen.getByLabelText('Performed by (user ID)').fill(ACTOR);
		await screen.getByRole('button', { name: 'Apply filters' }).click();

		expect(goto).toHaveBeenCalledExactlyOnceWith(`/admin/audit?actor=${ACTOR}&action=Logout`, {
			replace: false,
			reset: true
		});
	});

	it('clears every filter back to the bare page', async () => {
		const screen = await renderPage(
			{ ...EMPTY_AUDIT_LOG_FILTERS, actor: ACTOR },
			`?actor=${ACTOR}`
		);

		await screen.getByRole('button', { name: 'Clear filters' }).click();

		expect(goto).toHaveBeenCalledExactlyOnceWith('/admin/audit', { replace: false, reset: true });
	});

	it('keeps the filters when paging and replaces the history entry', async () => {
		const screen = await renderPage(
			{ ...EMPTY_AUDIT_LOG_FILTERS, action: 'Logout' },
			'?action=Logout'
		);

		await screen.getByRole('button', { name: 'Go to next page' }).first().click();

		expect(goto).toHaveBeenCalledExactlyOnceWith('/admin/audit?action=Logout&page=2', {
			replace: true,
			reset: false
		});
	});
});

it('retries the same investigation without reporting zero or losing filter edits', async () => {
	const filters = { ...EMPTY_AUDIT_LOG_FILTERS, action: 'Logout' };
	const screen = await render(Page, { data: { user: MOCK_USER, filters, events: null } } as never);
	const actor = screen.getByLabelText('Performed by (user ID)');
	await actor.fill(ACTOR);
	await screen.getByRole('button', { name: 'Try again' }).click();
	expect(refreshAll).toHaveBeenCalledOnce();
	expect(screen.getByText('0 events').query()).toBeNull();
	await expect.element(actor).toHaveValue(ACTOR);
});

it('updates an open event after access changes and returns keyboard focus without navigation', async () => {
	const event = {
		id: 'event-1',
		userId: ACTOR,
		action: 'AdminDisableTwoFactor',
		createdAt: '2026-03-15T00:15:00Z'
	};
	const props = (allowed: boolean) =>
		({
			data: {
				user: {
					...MOCK_USER,
					permissions: allowed
						? ['audit.view', 'platform.users.view', 'platform.users.view_pii']
						: ['audit.view']
				},
				filters: EMPTY_AUDIT_LOG_FILTERS,
				events: {
					items: [{ ...event, metadata: allowed ? '{"reason":"synthetic"}' : null }],
					totalCount: 1,
					pageNumber: 1,
					totalPages: 1
				}
			}
		}) as never;
	const screen = await render(Page, props(true));
	const row = screen.getByRole('button', { name: /0305e82c3301/ });
	(row.element() as HTMLElement).focus();
	await userEvent.keyboard('{Enter}');
	const dialog = browserPage.getByRole('dialog');
	await expect.element(dialog.getByRole('link')).toBeVisible();
	expect(dialog.element().textContent).toContain('synthetic');
	await screen.rerender(props(false));
	await expect.element(dialog.getByText(/hidden for privacy/)).toBeVisible();
	expect(dialog.element().textContent).not.toContain('synthetic');
	expect(dialog.element().textContent).toContain('UTC');
	expect(dialog.getByRole('link').query()).toBeNull();
	await userEvent.keyboard('{Escape}');
	await expect.element(row).toHaveFocus();
	expect(goto).not.toHaveBeenCalled();
});
