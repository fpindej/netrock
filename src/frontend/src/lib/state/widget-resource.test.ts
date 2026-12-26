import { describe, expect, it, vi } from 'vitest';
import { createWidgetResource, type WidgetFetchResult } from '#lib/state';

function ok(data: number[]): WidgetFetchResult<number[]> {
	return { data, response: new Response(null, { status: 200 }) };
}

function failed(status: number): WidgetFetchResult<number[]> {
	return { error: {}, response: new Response(null, { status }) };
}

const isEmpty = (data: number[]) => data.length === 0;

describe('createWidgetResource', () => {
	it('never calls the fetcher without the permission and reports unavailable', async () => {
		const fetcher = vi.fn(() => Promise.resolve(ok([1])));
		const resource = createWidgetResource(fetcher, { allowed: false });

		resource.ensure();
		await resource.load();

		expect(fetcher).not.toHaveBeenCalled();
		expect(resource.status).toBe('unavailable');
		expect(resource.data).toBeNull();
	});

	it('starts idle and loads once on ensure', async () => {
		const fetcher = vi.fn(() => Promise.resolve(ok([1, 2])));
		const resource = createWidgetResource(fetcher, { allowed: true, isEmpty });
		expect(resource.status).toBe('idle');

		resource.ensure();
		resource.ensure();
		expect(resource.status).toBe('loading');
		await vi.waitFor(() => {
			expect(resource.status).toBe('ready');
		});

		expect(fetcher).toHaveBeenCalledOnce();
		expect(resource.data).toEqual([1, 2]);
	});

	it('reports empty data as empty', async () => {
		const resource = createWidgetResource(() => Promise.resolve(ok([])), {
			allowed: true,
			isEmpty
		});

		await resource.load();

		expect(resource.status).toBe('empty');
	});

	it.each([403, 404])('reports a %i as unavailable', async (status) => {
		const resource = createWidgetResource(() => Promise.resolve(failed(status)), {
			allowed: true
		});

		await resource.load();

		expect(resource.status).toBe('unavailable');
	});

	it.each([400, 429, 500, 503])('reports a %i as failed', async (status) => {
		const resource = createWidgetResource(() => Promise.resolve(failed(status)), {
			allowed: true
		});

		await resource.load();

		expect(resource.status).toBe('failed');
	});

	it('reports a network error as failed and recovers on retry', async () => {
		const fetcher = vi
			.fn<() => Promise<WidgetFetchResult<number[]>>>()
			.mockRejectedValueOnce(new TypeError('Failed to fetch'))
			.mockResolvedValueOnce(ok([3]));
		const resource = createWidgetResource(fetcher, { allowed: true });

		await resource.load();
		expect(resource.status).toBe('failed');

		await resource.load();
		expect(resource.status).toBe('ready');
		expect(resource.data).toEqual([3]);
	});

	it('drops data that loaded before a failed retry', async () => {
		const fetcher = vi
			.fn<() => Promise<WidgetFetchResult<number[]>>>()
			.mockResolvedValueOnce(ok([1]))
			.mockResolvedValueOnce(failed(403));
		const resource = createWidgetResource(fetcher, { allowed: true });

		await resource.load();
		await resource.load();

		expect(resource.status).toBe('unavailable');
		expect(resource.data).toBeNull();
	});

	it('keeps only the latest response when loads overlap', async () => {
		let resolveFirst: (value: WidgetFetchResult<number[]>) => void = () => {};
		const fetcher = vi
			.fn<() => Promise<WidgetFetchResult<number[]>>>()
			.mockReturnValueOnce(
				new Promise((resolve) => {
					resolveFirst = resolve;
				})
			)
			.mockResolvedValueOnce(ok([2]));
		const resource = createWidgetResource(fetcher, { allowed: true });

		const first = resource.load();
		await resource.load();
		resolveFirst(ok([1]));
		await first;

		expect(resource.data).toEqual([2]);
	});
});
