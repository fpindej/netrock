import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { goto } from '$app/navigation';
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
