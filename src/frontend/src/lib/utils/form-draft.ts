/**
 * Short-lived form drafts kept in `sessionStorage`, or in the storage a caller passes.
 *
 * A draft only holds the fields it is told to allow, carries the time it was
 * last changed, and is dropped once it is older than its TTL. It lives in
 * `sessionStorage`, so it is scoped to the tab session, but browsers can bring
 * it back (reopening a closed tab, session restore, duplicating a tab): the TTL
 * is the real limit on how long it stays. Never allow fields that hold secrets
 * or contact PII (passwords, email, phone number).
 *
 * Expiry is enforced in place, not only when the form reads the draft: every
 * load or save of a live draft schedules its removal for the moment its TTL
 * ends, and calling `load()` at app start removes a draft that expired while
 * no page was open (for example one brought back by tab restore).
 *
 * Storage is resolved lazily on every call so the helper is safe to create
 * during SSR, and every storage access is guarded because browsers may block
 * or throw on storage (private mode, disabled cookies, quota).
 */

/** The storage operations a draft needs. */
export type DraftStorage = Pick<Storage, 'getItem' | 'setItem' | 'removeItem'>;

/** Options for {@link createFormDraft}. */
export interface FormDraftOptions<K extends string> {
	/** Storage key the draft is kept under. */
	key: string;
	/** How long a draft stays valid after its last change, in milliseconds. */
	ttlMs: number;
	/** The only fields that are ever written to or read from storage. */
	fields: readonly K[];
	/** Where the draft is kept instead of `sessionStorage`. */
	storage?: DraftStorage;
}

/** A persisted, field-filtered form draft. */
export interface FormDraft<K extends string> {
	/**
	 * Returns the stored draft, or `null` when there is none or it is expired or invalid.
	 * Expired and invalid drafts are removed, and a live one is scheduled for removal
	 * when its TTL ends, so calling it also purges.
	 */
	load(): Partial<Record<K, string>> | null;
	/** Stores the allowed, non-empty fields of `values`; removes the draft when none remain. */
	save(values: Partial<Record<K, unknown>>): void;
	/** Removes the draft. */
	clear(): void;
}

interface StoredDraft {
	savedAt: number;
	values: Record<string, unknown>;
}

/**
 * Returns the named Web Storage, or `null` where it is not defined (SSR) or
 * where reading it throws (blocked storage).
 */
function getStorage(name: 'localStorage' | 'sessionStorage'): Storage | null {
	try {
		// The DOM types declare both storages as always present; they are not during SSR.
		return typeof globalThis[name] === 'undefined' ? null : globalThis[name];
	} catch {
		return null;
	}
}

function isStoredDraft(value: unknown): value is StoredDraft {
	if (typeof value !== 'object' || value === null) return false;
	const candidate = value as Record<string, unknown>;
	return (
		typeof candidate.savedAt === 'number' &&
		Number.isFinite(candidate.savedAt) &&
		typeof candidate.values === 'object' &&
		candidate.values !== null
	);
}

/**
 * Removes `localStorage` keys left behind by older draft implementations
 * without reading them. Call it once at app start so stale drafts are removed
 * even on devices that never open the form again.
 */
export function removeLegacyFormDrafts(keys: readonly string[]): void {
	for (const key of keys) {
		try {
			getStorage('localStorage')?.removeItem(key);
		} catch {
			/* localStorage may be unavailable */
		}
	}
}

/**
 * Creates a draft store for a form.
 *
 * The TTL counts from the last change: saving values identical to a still-valid
 * stored draft keeps its original timestamp, so re-rendering or reloading the
 * page does not extend the draft's life. Once a draft has expired, the next
 * save starts a new one.
 */
export function createFormDraft<K extends string>(options: FormDraftOptions<K>): FormDraft<K> {
	const { key, ttlMs, fields } = options;
	const resolveStorage = () => options.storage ?? getStorage('sessionStorage');
	let expiryTimer: ReturnType<typeof setTimeout> | undefined;

	function scheduleExpiry(savedAt: number) {
		clearTimeout(expiryTimer);
		// load() removes the draft once it has expired.
		expiryTimer = setTimeout(load, Math.max(0, savedAt + ttlMs - Date.now()));
	}

	function pick(values: Partial<Record<K, unknown>>): Partial<Record<K, string>> {
		const picked: Partial<Record<K, string>> = {};
		for (const field of fields) {
			const value = values[field];
			if (typeof value === 'string' && value !== '') picked[field] = value;
		}
		return picked;
	}

	function sameValues(a: Partial<Record<K, string>>, b: Partial<Record<K, string>>): boolean {
		return fields.every((field) => a[field] === b[field]);
	}

	function clear() {
		clearTimeout(expiryTimer);
		expiryTimer = undefined;
		try {
			resolveStorage()?.removeItem(key);
		} catch {
			/* sessionStorage may be unavailable */
		}
	}

	function load(): Partial<Record<K, string>> | null {
		try {
			const raw = resolveStorage()?.getItem(key);
			if (!raw) return null;
			const parsed: unknown = JSON.parse(raw);
			if (!isStoredDraft(parsed)) {
				clear();
				return null;
			}
			const age = Date.now() - parsed.savedAt;
			if (age < 0 || age >= ttlMs) {
				clear();
				return null;
			}
			const values = pick(parsed.values as Partial<Record<K, unknown>>);
			if (Object.keys(values).length === 0) {
				clear();
				return null;
			}
			scheduleExpiry(parsed.savedAt);
			return values;
		} catch {
			clear();
			return null;
		}
	}

	function save(values: Partial<Record<K, unknown>>) {
		const picked = pick(values);
		if (Object.keys(picked).length === 0) {
			clear();
			return;
		}
		try {
			const storage = resolveStorage();
			if (!storage) return;
			const existing = load();
			if (existing && sameValues(existing, picked)) return;
			const draft: StoredDraft = { savedAt: Date.now(), values: picked };
			storage.setItem(key, JSON.stringify(draft));
			scheduleExpiry(draft.savedAt);
		} catch {
			/* sessionStorage may be unavailable or full */
		}
	}

	return { load, save, clear };
}
