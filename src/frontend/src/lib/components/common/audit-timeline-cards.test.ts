import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import { AuditTrailCard } from '#lib/components/admin';
import { ActivityLog } from '#lib/components/settings';
import type { AuditTimelineFailure } from '#lib/state';
import { buttonClassesFor } from '../../../test-utils';

// Effects never run in a server render, so the cards get a timeline that already settled.
const settled = vi.hoisted(() => ({ failure: null as AuditTimelineFailure | null }));

vi.mock('#lib/state', async (importOriginal) => ({
	...(await importOriginal<object>()),
	createAuditTimeline: () => ({
		events: [],
		loading: false,
		loadingMore: false,
		hasMore: false,
		failure: settled.failure,
		load: vi.fn(),
		loadMore: vi.fn(),
		reset: vi.fn()
	})
}));

function renderTrail(failure: AuditTimelineFailure | null, canView = true): string {
	settled.failure = failure;
	return render(AuditTrailCard, { props: { userId: 'target', canView } }).body;
}

beforeEach(() => {
	settled.failure = null;
});

describe('ActivityLog', () => {
	it('offers a retry instead of the empty state when loading failed', () => {
		settled.failure = { kind: 'error' };
		const { body } = render(ActivityLog);

		expect(body).toContain('Could not load your activity.');
		expect(body).not.toContain('No activity recorded yet.');
		expect(buttonClassesFor(body, 'Try again')).toContain('min-h-11');
	});

	it('shows the empty state without a retry when there is no activity', () => {
		const { body } = render(ActivityLog);

		expect(body).toContain('No activity recorded yet.');
		expect(body).not.toContain('Try again');
	});
});

describe('AuditTrailCard', () => {
	it('offers a retry instead of the empty state when loading failed', () => {
		const body = renderTrail({ kind: 'error' });

		expect(body).toContain('Could not load the audit trail.');
		expect(body).not.toContain('No audit events yet.');
		expect(buttonClassesFor(body, 'Try again')).toContain('min-h-11');
	});

	it.each<[string, AuditTimelineFailure | null, boolean]>([
		['at or above your level', null, false],
		['at or above your level', { kind: 'forbidden', code: 'admin_hierarchy_insufficient' }, true],
		[
			'You do not have permission',
			{ kind: 'forbidden', code: 'auth_insufficient_permissions' },
			true
		],
		['This user could not be found.', { kind: 'notFound' }, true]
	])('shows "%s" without a retry for %o', (message, failure, canView) => {
		const body = renderTrail(failure, canView);

		expect(body).toContain(message);
		expect(body).not.toContain('Try again');
	});
});
