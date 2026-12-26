/**
 * State of one dashboard widget's data:
 * - `idle`: not requested yet (shown as loading)
 * - `loading`: a request is in flight
 * - `ready`: data arrived and has something to show
 * - `empty`: data arrived but has nothing to show
 * - `failed`: the request failed and may succeed on retry
 * - `unavailable`: the caller may not read this data (no permission, a 403 or a 404), so a retry
 *   would not help
 */
export type WidgetStatus = 'idle' | 'loading' | 'ready' | 'empty' | 'failed' | 'unavailable';

/** The shape `openapi-fetch` resolves with. */
export interface WidgetFetchResult<T> {
	data?: T;
	error?: unknown;
	response: Response;
}

interface WidgetResourceOptions<T> {
	/**
	 * Whether the caller holds the permission the endpoint requires. When false the fetcher is never
	 * called and the resource stays `unavailable`, so the page sends no request it knows will fail.
	 */
	allowed: boolean;
	/** Whether the data has nothing to show. Defaults to never empty. */
	isEmpty?: (data: T) => boolean;
}

/** Statuses after which a retry cannot succeed: the caller may not read the data. */
const UNAVAILABLE_STATUSES: ReadonlySet<number> = new Set([403, 404]);

/** One widget's data, loaded on demand and retried on its own. */
export interface WidgetResource<T> {
	readonly status: WidgetStatus;
	/** The last data that loaded, or null before it does and after a failure. */
	readonly data: T | null;
	/** Loads the data unless it was requested already. Call from an `$effect`. */
	ensure(): void;
	/** Loads the data again, whatever its status. */
	load(): Promise<void>;
}

/**
 * Creates the state behind one widget. Each resource loads and retries independently, so one
 * failing endpoint never blanks the rest of the page. A 502 or 503 is reported as `failed`; the
 * backend monitor already swaps the whole page for the offline error page in that case.
 */
export function createWidgetResource<T>(
	fetcher: () => Promise<WidgetFetchResult<T>>,
	options: WidgetResourceOptions<T>
): WidgetResource<T> {
	const isEmpty = options.isEmpty ?? (() => false);
	let status = $state<WidgetStatus>(options.allowed ? 'idle' : 'unavailable');
	let data = $state<T | null>(null);
	let session = 0;

	async function load(): Promise<void> {
		if (!options.allowed) return;
		const current = ++session;
		status = 'loading';

		let result: WidgetFetchResult<T> | null;
		try {
			result = await fetcher();
		} catch {
			result = null;
		}
		if (current !== session) return;

		if (result?.response.ok && result.data !== undefined) {
			data = result.data;
			status = isEmpty(result.data) ? 'empty' : 'ready';
			return;
		}
		data = null;
		status = result && UNAVAILABLE_STATUSES.has(result.response.status) ? 'unavailable' : 'failed';
	}

	return {
		get status() {
			return status;
		},
		get data() {
			return data;
		},
		ensure() {
			if (status === 'idle') void load();
		},
		load
	};
}
