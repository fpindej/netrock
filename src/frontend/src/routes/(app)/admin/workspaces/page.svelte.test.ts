import { afterEach, describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import * as m from '#lib/paraglide/messages';
import type { WorkspaceEntry } from '#lib/types';
import { MOCK_USER, textOf } from '../../../../test-utils';
import Page from './+page.svelte';

// The directory carries no owner eligibility, so the ownership guidance must stay one page-level
// explanation: never repeated per row, never chosen from a row's status.

const originalGetLocale = getLocale;

const entry = (id: string, status: WorkspaceEntry['status'], offer = false): WorkspaceEntry => ({
	id,
	name: `Studio ${status}`,
	status,
	offerId: offer ? '0195f0a0-0000-7000-8000-0000000000ff' : null,
	offerExpiresAt: offer ? '2026-04-15T20:00:00Z' : null
});

function renderDirectory(
	items: WorkspaceEntry[],
	permissions: string[] = [],
	destinations: [] | null = []
) {
	const data = {
		user: { ...MOCK_USER, roles: [...MOCK_USER.roles], permissions },
		catalog: { multiple: true, totalCount: items.length, items },
		destinations,
		pageNumber: 1,
		pageSize: 10
	};
	return render(Page, { props: { data } as never }).body;
}

const count = (text: string, phrase: string) => text.split(phrase).length - 1;

describe('admin workspace directory ownership guidance', () => {
	afterEach(() => overwriteGetLocale(originalGetLocale));

	it.each([
		[
			'mixed',
			[
				entry('0195f0a0-0000-7000-8000-000000000001', 'Active'),
				entry('0195f0a0-0000-7000-8000-000000000002', 'Pending', true),
				entry('0195f0a0-0000-7000-8000-000000000003', 'Suspended')
			]
		],
		[
			'all enabled',
			[
				entry('0195f0a0-0000-7000-8000-000000000001', 'Active'),
				entry('0195f0a0-0000-7000-8000-000000000002', 'Active')
			]
		],
		[
			'all awaiting an owner',
			[
				entry('0195f0a0-0000-7000-8000-000000000001', 'Pending'),
				entry('0195f0a0-0000-7000-8000-000000000002', 'Pending', true)
			]
		],
		['empty', []]
	] as const)('explains ownership once for a %s directory', (_, items) => {
		const body = renderDirectory([...items], ['workspaces.manage']);
		const text = textOf(body);

		expect(count(text, m.workspace_catalog_ownership_help())).toBe(1);
		expect(count(text, m.workspace_catalog_ownership_owner_title())).toBe(1);
		expect(count(text, m.workspace_catalog_ownership_recovery_title())).toBe(1);
	});

	it.each(['en', 'cs'] as const)(
		'names the owner handover path and the recovery condition in %s',
		(locale) => {
			overwriteGetLocale(() => locale);
			const text = textOf(
				renderDirectory([entry('0195f0a0-0000-7000-8000-000000000001', 'Active')])
			);

			for (const label of [
				m.workspace_members(),
				m.workspace_transfer_action(),
				m.nav_dashboard(),
				m.workspace_catalog_nominate(),
				m.workspace_catalog_recover(),
				m.workspace_support_diagnostics(),
				m.workspace_support_frozen_label()
			])
				expect(text).toContain(label);
			expect(text).toContain(
				m.workspace_catalog_ownership_owner({
					members: m.workspace_members(),
					offer: m.workspace_transfer_action(),
					home: m.nav_dashboard()
				})
			);
		}
	);

	it('requires a successful directory lookup before hinting that a membership is missing', () => {
		const items = [entry('0195f0a0-0000-7000-8000-000000000001', 'Active')];
		expect(textOf(renderDirectory(items))).toContain(m.workspace_membership_required());
		expect(textOf(renderDirectory(items, [], null))).not.toContain(
			m.workspace_membership_required()
		);
	});

	it('keeps the disclosure summary at least 44px tall', () => {
		const body = renderDirectory([]);
		const summary = body.match(/<summary[^>]*class="([^"]*)"/);
		expect(summary?.[1]?.split(/\s+/)).toContain('min-h-11');
	});
});
