import { beforeEach, describe, expect, it, vi } from 'vitest';
import { toast } from '#lib/components/ui/sonner';
import { createAuditTimeline } from '#lib/state';
import type { AuditEvent, AuditEventPage } from '#lib/types';

type FetchPage = Parameters<typeof createAuditTimeline>[0];
type PageResult = Awaited<ReturnType<FetchPage>>;

const FIRST: AuditEvent = { id: '1', action: 'LoginSuccess', createdAt: '2026-01-02T00:00:00Z' };
const OLDER: AuditEvent = { id: '2', action: 'Register', createdAt: '2026-01-01T00:00:00Z' };

function page(pageNumber: number, items: AuditEvent[], hasNextPage = false): PageResult {
	const data: AuditEventPage = {
		items,
		pageNumber,
		pageSize: 1,
		totalCount: 2,
		totalPages: 2,
		hasPreviousPage: pageNumber > 1,
		hasNextPage
	};
	return { data, response: new Response() };
}

function failed(status: number, code?: string): PageResult {
	return { error: { code }, response: new Response(null, { status }) };
}

const fetchPage = vi.fn<FetchPage>();

async function loadedTimeline() {
	const timeline = createAuditTimeline(fetchPage);
	fetchPage.mockResolvedValueOnce(page(1, [FIRST], true));
	await timeline.load();
	return timeline;
}

beforeEach(() => {
	fetchPage.mockReset();
	vi.spyOn(toast, 'error').mockReturnValue('');
});

describe('createAuditTimeline first page', () => {
	it('reports a thrown request and recovers on retry', async () => {
		const timeline = createAuditTimeline(fetchPage);
		fetchPage.mockRejectedValueOnce(new TypeError('Failed to fetch'));
		await timeline.load();

		expect(timeline.loading).toBe(false);
		expect(timeline.failure).toEqual({ kind: 'error' });

		fetchPage.mockResolvedValueOnce(page(1, [FIRST]));
		const retry = timeline.load();
		expect(timeline.loading).toBe(true);
		expect(timeline.failure).toBeNull();
		await retry;

		expect(timeline.loading).toBe(false);
		expect(timeline.events).toEqual([FIRST]);
	});

	it.each([
		[401, { kind: 'error' }],
		[403, { kind: 'forbidden', code: 'some_code' }],
		[404, { kind: 'notFound' }],
		[429, { kind: 'error' }],
		[500, { kind: 'error' }]
	])('reports a %i response', async (status, failure) => {
		const timeline = createAuditTimeline(fetchPage);
		fetchPage.mockResolvedValueOnce(failed(status, 'some_code'));
		await timeline.load();

		expect(timeline.loading).toBe(false);
		expect(timeline.failure).toEqual(failure);
	});

	it('reports a successful response without a body', async () => {
		const timeline = createAuditTimeline(fetchPage);
		fetchPage.mockResolvedValueOnce({ response: new Response() });
		await timeline.load();

		expect(timeline.failure).toEqual({ kind: 'error' });
	});
});

describe('createAuditTimeline older pages', () => {
	it('skips events repeated across pages when newer events arrive', async () => {
		const timeline = await loadedTimeline();
		fetchPage.mockResolvedValueOnce(page(2, [FIRST, OLDER]));
		await timeline.loadMore();

		expect(timeline.events).toEqual([FIRST, OLDER]);
		expect(timeline.hasMore).toBe(false);
	});

	it('appends the next page', async () => {
		const timeline = await loadedTimeline();
		fetchPage.mockResolvedValueOnce(page(2, [OLDER]));
		await timeline.loadMore();

		expect(timeline.events).toEqual([FIRST, OLDER]);
		expect(timeline.hasMore).toBe(false);
	});

	it.each([
		['a thrown request', () => Promise.reject(new TypeError('Failed to fetch'))],
		['a 500', () => Promise.resolve(failed(500))],
		['a 429', () => Promise.resolve(failed(429))]
	])('keeps the events after %s and requests the same page again', async (_, respond) => {
		const timeline = await loadedTimeline();
		fetchPage.mockImplementationOnce(respond);
		await timeline.loadMore();

		expect(timeline.events).toEqual([FIRST]);
		expect(timeline.hasMore).toBe(true);
		expect(timeline.loadingMore).toBe(false);
		expect(timeline.failure).toBeNull();
		expect(toast.error).toHaveBeenCalledExactlyOnceWith(
			'Could not load older events. Please try again.'
		);

		fetchPage.mockResolvedValueOnce(page(2, [OLDER]));
		await timeline.loadMore();
		expect(fetchPage.mock.calls).toEqual([[1], [2], [2]]);
		expect(timeline.events).toEqual([FIRST, OLDER]);
	});

	it.each([502, 503])('leaves a %i to the backend monitor', async (status) => {
		const timeline = await loadedTimeline();
		fetchPage.mockResolvedValueOnce(failed(status));
		await timeline.loadMore();

		expect(timeline.events).toEqual([FIRST]);
		expect(timeline.loadingMore).toBe(false);
		expect(toast.error).not.toHaveBeenCalled();
	});

	it.each([
		[401, { kind: 'error' }],
		[403, { kind: 'forbidden', code: 'some_code' }],
		[404, { kind: 'notFound' }]
	])('drops the events after a %i', async (status, failure) => {
		const timeline = await loadedTimeline();
		fetchPage.mockResolvedValueOnce(failed(status, 'some_code'));
		await timeline.loadMore();

		expect(timeline.events).toEqual([]);
		expect(timeline.hasMore).toBe(false);
		expect(timeline.loadingMore).toBe(false);
		expect(timeline.failure).toEqual(failure);
	});
});

describe('createAuditTimeline stale responses', () => {
	it('ignores a first page that arrives after a newer load', async () => {
		const timeline = createAuditTimeline(fetchPage);
		const slow = Promise.withResolvers<PageResult>();
		fetchPage.mockReturnValueOnce(slow.promise);
		const stale = timeline.load();
		fetchPage.mockResolvedValueOnce(page(1, [OLDER]));
		await timeline.load();
		slow.resolve(page(1, [FIRST]));
		await stale;

		expect(timeline.events).toEqual([OLDER]);
	});

	it('ignores an older page that fails after a newer load started', async () => {
		const timeline = await loadedTimeline();
		const slow = Promise.withResolvers<PageResult>();
		fetchPage.mockReturnValueOnce(slow.promise);
		const stale = timeline.loadMore();
		fetchPage.mockReturnValueOnce(new Promise(() => undefined));
		void timeline.load();
		slow.reject(new TypeError('Failed to fetch'));
		await stale;

		expect(timeline.events).toEqual([]);
		expect(timeline.loading).toBe(true);
		expect(timeline.loadingMore).toBe(false);
		expect(toast.error).not.toHaveBeenCalled();
	});

	it('drops the events and the request in flight on reset', async () => {
		const timeline = await loadedTimeline();
		const slow = Promise.withResolvers<PageResult>();
		fetchPage.mockReturnValueOnce(slow.promise);
		const stale = timeline.loadMore();
		timeline.reset();
		slow.resolve(page(2, [OLDER]));
		await stale;

		expect(timeline.events).toEqual([]);
	});
});
