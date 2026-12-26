import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import type { AuditEvent } from '#lib/types';
import AuditLogList from './AuditLogList.svelte';

const EVENTS: AuditEvent[] = [
	{
		id: 'e1',
		userId: '3f2504e0-4f89-11d3-9a0c-0305e82c3301',
		action: 'AdminDeleteRole',
		targetEntityType: 'Role',
		targetEntityId: 'a1b2c3d4-0000-4000-8000-000000000001',
		metadata: '{"role":"Support"}',
		createdAt: '2026-01-02T10:00:00Z'
	},
	{
		id: 'e2',
		userId: null,
		action: 'LoginFailure',
		targetEntityType: null,
		targetEntityId: null,
		metadata: null,
		createdAt: '2026-01-01T10:00:00Z'
	}
];

describe('AuditLogList', () => {
	it('shows who performed each event, anonymous when no user did', () => {
		const { body } = render(AuditLogList, {
			props: { events: EVENTS, filtered: false, linkUsers: true }
		});

		expect(body).toContain('By 0305e82c3301');
		expect(body).toContain('Anonymous');
		expect(body).toContain('Role: Support');
	});

	it('renders each event as a 44px button that opens its detail', () => {
		const { body } = render(AuditLogList, {
			props: { events: EVENTS, filtered: false, linkUsers: false }
		});

		const buttons = [...body.matchAll(/<button[^>]*type="button"[^>]*class="([^"]*)"/g)];
		expect(buttons).toHaveLength(EVENTS.length);
		for (const [, classes] of buttons) expect(classes).toContain('min-h-11');
	});

	it.each([
		[false, 'No audit events yet.'],
		[true, 'No events match these filters.']
	])('with filtered %s and no events says "%s"', (filtered, message) => {
		const { body } = render(AuditLogList, { props: { events: [], filtered, linkUsers: false } });

		expect(body).toContain(message);
	});
});
