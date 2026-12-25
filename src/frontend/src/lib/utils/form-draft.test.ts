/**
 * Tests for the sessionStorage-backed form draft helper.
 *
 * Runs in node environment - sessionStorage and localStorage are stubbed with
 * Map-backed fakes, and time is controlled with fake timers.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createFormDraft, removeLegacyFormDrafts } from './form-draft';

class MemoryStorage implements Storage {
	private readonly items = new Map<string, string>();

	get length(): number {
		return this.items.size;
	}

	clear(): void {
		this.items.clear();
	}

	getItem(key: string): string | null {
		return this.items.get(key) ?? null;
	}

	key(index: number): string | null {
		return [...this.items.keys()][index] ?? null;
	}

	removeItem(key: string): void {
		this.items.delete(key);
	}

	setItem(key: string, value: string): void {
		this.items.set(key, value);
	}
}

const KEY = 'test-draft';
const TTL = 30 * 60 * 1000;
const START = new Date('2026-01-01T12:00:00Z');

let session: MemoryStorage;
let local: MemoryStorage;

function createDraft() {
	return createFormDraft({
		key: KEY,
		ttlMs: TTL,
		fields: ['firstName', 'lastName']
	});
}

function storeRaw(value: unknown) {
	session.setItem(KEY, JSON.stringify(value));
}

beforeEach(() => {
	vi.useFakeTimers();
	vi.setSystemTime(START);
	session = new MemoryStorage();
	local = new MemoryStorage();
	vi.stubGlobal('sessionStorage', session);
	vi.stubGlobal('localStorage', local);
});

afterEach(() => {
	vi.useRealTimers();
	vi.unstubAllGlobals();
});

describe('createFormDraft', () => {
	describe('save and load', () => {
		it('round-trips allowed fields through sessionStorage', () => {
			const draft = createDraft();

			draft.save({ firstName: 'Jane', lastName: 'Doe' });

			expect(draft.load()).toEqual({ firstName: 'Jane', lastName: 'Doe' });
			expect(local.length).toBe(0);
		});

		it('uses only the given storage when one is passed', () => {
			const custom = new MemoryStorage();
			const draft = createFormDraft({
				key: KEY,
				ttlMs: TTL,
				fields: ['firstName'],
				storage: custom
			});

			draft.save({ firstName: 'Jane' });

			expect(draft.load()).toEqual({ firstName: 'Jane' });
			expect(session.length).toBe(0);

			vi.advanceTimersByTime(TTL);
			expect(custom.length).toBe(0);
		});

		it('never writes fields outside the allow-list', () => {
			const draft = createFormDraft<string>({
				key: KEY,
				ttlMs: TTL,
				fields: ['firstName', 'lastName']
			});

			draft.save({
				firstName: 'Jane',
				lastName: 'Doe',
				email: 'jane@example.com',
				phoneNumber: '+420123456789',
				password: 'hunter2'
			});

			const raw = session.getItem(KEY) ?? '';
			expect(raw).not.toContain('jane@example.com');
			expect(raw).not.toContain('+420123456789');
			expect(raw).not.toContain('hunter2');
			expect(draft.load()).toEqual({ firstName: 'Jane', lastName: 'Doe' });
		});

		it('ignores fields outside the allow-list and non-string values on load', () => {
			storeRaw({
				savedAt: START.getTime(),
				values: { firstName: 'Jane', lastName: 42, email: 'jane@example.com' }
			});

			expect(createDraft().load()).toEqual({ firstName: 'Jane' });
		});

		it('removes the draft instead of storing an empty one', () => {
			const draft = createDraft();
			draft.save({ firstName: 'Jane' });

			draft.save({ firstName: '', lastName: '' });

			expect(session.getItem(KEY)).toBeNull();
		});

		it('returns null when nothing is stored', () => {
			expect(createDraft().load()).toBeNull();
		});
	});

	describe('TTL', () => {
		it('keeps a draft just under the TTL', () => {
			const draft = createDraft();
			draft.save({ firstName: 'Jane' });

			vi.advanceTimersByTime(TTL - 1);

			expect(draft.load()).toEqual({ firstName: 'Jane' });
		});

		it('drops and removes a draft exactly at the TTL', () => {
			const draft = createDraft();
			draft.save({ firstName: 'Jane' });

			vi.advanceTimersByTime(TTL);

			expect(draft.load()).toBeNull();
			expect(session.getItem(KEY)).toBeNull();
		});

		it('drops and removes a draft past the TTL', () => {
			const draft = createDraft();
			draft.save({ firstName: 'Jane' });

			vi.advanceTimersByTime(TTL + 60_000);

			expect(draft.load()).toBeNull();
			expect(session.getItem(KEY)).toBeNull();
		});

		it('drops a draft stamped in the future', () => {
			storeRaw({ savedAt: START.getTime() + 60_000, values: { firstName: 'Jane' } });

			expect(createDraft().load()).toBeNull();
			expect(session.getItem(KEY)).toBeNull();
		});

		it('restarts the TTL when the values change', () => {
			const draft = createDraft();
			draft.save({ firstName: 'Jane' });
			vi.advanceTimersByTime(TTL - 1000);

			draft.save({ firstName: 'Janet' });
			vi.advanceTimersByTime(TTL - 1000);

			expect(draft.load()).toEqual({ firstName: 'Janet' });
		});

		it('does not extend the TTL when saving unchanged values', () => {
			const draft = createDraft();
			draft.save({ firstName: 'Jane' });
			vi.advanceTimersByTime(TTL - 1000);

			draft.save({ firstName: 'Jane' });
			vi.advanceTimersByTime(1000);

			expect(draft.load()).toBeNull();
		});
	});

	describe('clear', () => {
		it('removes the stored draft', () => {
			const draft = createDraft();
			draft.save({ firstName: 'Jane' });

			draft.clear();

			expect(session.getItem(KEY)).toBeNull();
			expect(draft.load()).toBeNull();
		});

		it('cancels the scheduled removal', () => {
			const draft = createDraft();
			draft.save({ firstName: 'Jane' });

			draft.clear();

			expect(vi.getTimerCount()).toBe(0);
		});
	});

	describe('expiry in place', () => {
		it('removes a saved draft from storage when its TTL ends, without a load', () => {
			createDraft().save({ firstName: 'Jane' });

			vi.advanceTimersByTime(TTL - 1);
			expect(session.getItem(KEY)).not.toBeNull();

			vi.advanceTimersByTime(1);
			expect(session.getItem(KEY)).toBeNull();
		});

		it('purges a draft that expired while no page was open on the next load', () => {
			storeRaw({ savedAt: START.getTime() - TTL, values: { firstName: 'Jane' } });

			expect(createDraft().load()).toBeNull();
			expect(session.getItem(KEY)).toBeNull();
		});

		it('schedules removal of a live draft found on load for when its TTL ends', () => {
			storeRaw({ savedAt: START.getTime() - (TTL - 1000), values: { firstName: 'Jane' } });

			expect(createDraft().load()).toEqual({ firstName: 'Jane' });

			vi.advanceTimersByTime(999);
			expect(session.getItem(KEY)).not.toBeNull();

			vi.advanceTimersByTime(1);
			expect(session.getItem(KEY)).toBeNull();
		});

		it('moves the scheduled removal when the values change', () => {
			const draft = createDraft();
			draft.save({ firstName: 'Jane' });

			vi.advanceTimersByTime(TTL / 2);
			draft.save({ firstName: 'Janet' });

			vi.advanceTimersByTime(TTL / 2);
			expect(session.getItem(KEY)).not.toBeNull();

			vi.advanceTimersByTime(TTL / 2);
			expect(session.getItem(KEY)).toBeNull();
			expect(vi.getTimerCount()).toBe(0);
		});

		it('removes a stored draft that holds no allowed fields on load', () => {
			storeRaw({ savedAt: START.getTime(), values: { email: 'jane@example.com' } });

			expect(createDraft().load()).toBeNull();
			expect(session.getItem(KEY)).toBeNull();
		});
	});

	describe('invalid entries', () => {
		it.each([
			['corrupt JSON', '{not json'],
			['a non-object', '"text"'],
			['a missing timestamp', JSON.stringify({ values: { firstName: 'Jane' } })],
			['a non-numeric timestamp', JSON.stringify({ savedAt: 'now', values: {} })],
			['missing values', JSON.stringify({ savedAt: START.getTime() })]
		])('drops and removes %s', (_label, raw) => {
			session.setItem(KEY, raw);

			expect(createDraft().load()).toBeNull();
			expect(session.getItem(KEY)).toBeNull();
		});
	});

	describe('unavailable storage', () => {
		it('does not throw when storage throws on every call', () => {
			const throwing = {
				getItem: vi.fn(() => {
					throw new Error('blocked');
				}),
				setItem: vi.fn(() => {
					throw new Error('blocked');
				}),
				removeItem: vi.fn(() => {
					throw new Error('blocked');
				})
			};
			vi.stubGlobal('sessionStorage', throwing);
			vi.stubGlobal('localStorage', throwing);
			const draft = createDraft();

			expect(() => draft.save({ firstName: 'Jane' })).not.toThrow();
			expect(draft.load()).toBeNull();
			expect(() => draft.clear()).not.toThrow();
		});

		it('does nothing when storage is not defined (SSR)', () => {
			vi.stubGlobal('sessionStorage', undefined);
			vi.stubGlobal('localStorage', undefined);
			const draft = createDraft();

			expect(() => draft.save({ firstName: 'Jane' })).not.toThrow();
			expect(draft.load()).toBeNull();
			expect(() => draft.clear()).not.toThrow();
		});
	});
});

describe('removeLegacyFormDrafts', () => {
	it('removes the given localStorage keys without reading them', () => {
		local.setItem(
			'legacy-draft',
			JSON.stringify({ firstName: 'Old', email: 'old@example.com', phoneNumber: '+1' })
		);
		const getItem = vi.spyOn(local, 'getItem');

		removeLegacyFormDrafts(['legacy-draft']);

		expect(getItem).not.toHaveBeenCalled();
		expect(local.length).toBe(0);
	});

	it('leaves session drafts and unrelated localStorage keys alone', () => {
		const draft = createDraft();
		draft.save({ firstName: 'Jane' });
		local.setItem('theme', 'dark');
		local.setItem('legacy-draft', '{}');

		removeLegacyFormDrafts(['legacy-draft']);

		expect(local.getItem('theme')).toBe('dark');
		expect(draft.load()).toEqual({ firstName: 'Jane' });
	});

	it('does not throw when localStorage throws or is not defined', () => {
		vi.stubGlobal('localStorage', {
			removeItem: vi.fn(() => {
				throw new Error('blocked');
			})
		});
		expect(() => removeLegacyFormDrafts(['legacy-draft'])).not.toThrow();

		vi.stubGlobal('localStorage', undefined);
		expect(() => removeLegacyFormDrafts(['legacy-draft'])).not.toThrow();
	});
});
