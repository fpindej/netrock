import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { clearAllFormEdits, FORM_RECOVERY_TTL_MS, purgeFormEdits } from '#lib/utils';
import { createFormRecovery } from './form-recovery.svelte';

const ALICE = { userId: 'alice' };
const BOB = { userId: 'bob' };
const SAVED = { firstName: 'Ada', lastName: 'Lovelace', phoneNumber: '+420111222333', bio: 'Hi' };
const ROLE = { name: 'Support', description: 'First line' };
const ROLE_A = { ...ALICE, resourceId: 'role-a' };
const ROLE_B = { ...ALICE, resourceId: 'role-b' };

let stored: Map<string, string>;
let setItem: ReturnType<typeof vi.fn>;

/** Mounts a new profile form, as the page does after the error screen is gone. */
function mountProfile(scope = ALICE, saved = SAVED) {
	const form = createFormRecovery('profile', {
		firstName: '',
		lastName: '',
		phoneNumber: '',
		bio: ''
	});
	form.sync(scope, saved);
	form.persist();
	return form;
}

function mountRole(scope = ROLE_A, saved = ROLE, readOnly: ('name' | 'description')[] = []) {
	const form = createFormRecovery('role-edit', saved);
	form.sync(scope, saved, readOnly);
	form.persist();
	return form;
}

beforeEach(() => {
	vi.useFakeTimers();
	vi.setSystemTime(new Date('2026-01-01T12:00:00Z'));
	stored = new Map();
	setItem = vi.fn((key: string, value: string) => void stored.set(key, value));
	vi.stubGlobal('sessionStorage', {
		getItem: (key: string) => stored.get(key) ?? null,
		setItem,
		removeItem: (key: string) => void stored.delete(key)
	});
});

afterEach(() => {
	clearAllFormEdits();
	vi.useRealTimers();
	vi.unstubAllGlobals();
});

describe('createFormRecovery', () => {
	it('stores nothing for an untouched form', () => {
		const form = mountProfile();

		expect(setItem).not.toHaveBeenCalled();
		expect(form.restored).toBe(false);
		expect(mountProfile().values).toEqual(SAVED);
	});

	it('restores every edited field after the form was unmounted', () => {
		const edited = { firstName: 'Grace', lastName: '', phoneNumber: '+420999888777', bio: 'New' };
		const form = mountProfile();
		Object.assign(form.values, edited);
		form.persist();

		const remounted = mountProfile();

		expect(remounted.values).toEqual(edited);
		expect(remounted.restored).toBe(true);
	});

	it('never writes email, phone number or bio to web storage', () => {
		const profile = mountProfile();
		Object.assign(profile.values, { firstName: 'Grace', phoneNumber: '+420999', bio: 'Secret' });
		profile.persist();
		const empty = { email: '', firstName: '', lastName: '' };
		const invite = createFormRecovery('user-invite', empty);
		invite.sync(ALICE, empty);
		Object.assign(invite.values, { email: 'grace@example.com', firstName: 'Grace' });
		invite.persist();

		const raw = setItem.mock.calls.flat().join();
		expect(raw).toContain('Grace');
		expect(raw).not.toMatch(/\+420|Secret|Hi|email|phoneNumber|bio|example\.com/);

		const remounted = createFormRecovery('user-invite', empty);
		expect(remounted.sync(ALICE, empty)).toBe(true);
		expect(remounted.values.email).toBe('grace@example.com');
	});

	it('removes the edits once they are typed back to the saved values', () => {
		const form = mountProfile();
		form.values.firstName = 'Grace';
		form.persist();
		form.values.firstName = SAVED.firstName;
		form.persist();

		expect(stored.size).toBe(0);
	});

	it('restores nothing once the TTL has passed', () => {
		const form = mountProfile();
		Object.assign(form.values, { firstName: 'Grace', bio: 'New' });
		form.persist();

		vi.advanceTimersByTime(FORM_RECOVERY_TTL_MS);

		expect(stored.size).toBe(0);
		expect(mountProfile().values).toEqual(SAVED);
	});

	it('does not revive expired edits on refresh or when editing a different storage slot', () => {
		const form = mountProfile();
		Object.assign(form.values, { firstName: 'Grace', bio: 'New' });
		form.persist();
		vi.advanceTimersByTime(FORM_RECOVERY_TTL_MS);

		form.sync(ALICE, SAVED);
		form.persist();
		expect(stored.size).toBe(0);

		form.values.firstName = 'Marie';
		form.persist();
		expect(mountProfile().values).toEqual({ ...SAVED, firstName: 'Marie' });
	});

	it('never shows or keeps the edits of another user', () => {
		const form = mountProfile();
		Object.assign(form.values, { firstName: 'Grace', bio: 'New' });
		form.persist();

		expect(mountProfile(BOB).values).toEqual(SAVED);
		expect(stored.size).toBe(0);
		expect(mountProfile(ALICE).values).toEqual(SAVED);
	});

	it('does not carry edits over when the user changes under a mounted form', () => {
		const form = mountProfile();
		Object.assign(form.values, { firstName: 'Grace', bio: 'New' });
		form.persist();

		form.sync(BOB, SAVED);
		form.persist();

		expect(form.values).toEqual(SAVED);
		expect(stored.size).toBe(0);
	});

	it('does not apply the edits of one role to another', () => {
		const form = mountRole(ROLE_A);
		form.values.name = 'Helpdesk';
		form.persist();

		expect(mountRole(ROLE_B).values).toEqual(ROLE);
	});

	it('drops only the edits whose saved value changed meanwhile', () => {
		const form = mountRole();
		Object.assign(form.values, { name: 'Helpdesk', description: 'Second line' });
		form.persist();

		const remounted = mountRole(ROLE_A, { ...ROLE, name: 'Renamed' });

		expect(remounted.values).toEqual({ name: 'Renamed', description: 'Second line' });
	});

	it('does not report edits that were saved although the response was lost', () => {
		const form = mountRole();
		form.values.name = 'Helpdesk';
		form.persist();

		const remounted = mountRole(ROLE_A, { ...ROLE, name: 'Helpdesk' });

		expect(remounted.restored).toBe(false);
		expect(stored.size).toBe(0);
	});

	it('does not restore fields that became read-only', () => {
		const form = mountRole();
		Object.assign(form.values, { name: 'Helpdesk', description: 'Second line' });
		form.persist();

		const remounted = mountRole(ROLE_A, ROLE, ['name']);

		expect(remounted.values).toEqual({ name: ROLE.name, description: 'Second line' });
	});

	it('keeps edits when saved data refreshes under a mounted form, even without storage', () => {
		vi.stubGlobal('sessionStorage', undefined);
		const form = mountProfile();
		form.values.firstName = 'Grace';
		form.persist();

		form.sync(ALICE, { ...SAVED });

		expect(form.values.firstName).toBe('Grace');
	});

	it('clears saved edits on commit and takes the normalized saved value', () => {
		const form = mountProfile();
		form.values.firstName = 'Grace ';
		form.persist();

		form.commit({ ...form.values });
		form.persist();
		expect(stored.size).toBe(0);

		form.sync(ALICE, { ...SAVED, firstName: 'Grace' });
		expect(form.values.firstName).toBe('Grace');
	});

	it('keeps what was typed while the submit was in flight', () => {
		const form = mountProfile();
		form.values.firstName = 'Grace';
		const submitted = { ...form.values };
		form.values.firstName = 'Grace M.';

		form.commit(submitted);
		form.persist();
		form.sync(ALICE, { ...SAVED, firstName: 'Grace' });

		expect(form.values.firstName).toBe('Grace M.');
	});

	it('leaves the edits of another role alone when a late save commits', () => {
		const first = mountRole(ROLE_A);
		const second = mountRole(ROLE_B);
		second.values.name = 'Helpdesk';
		second.persist();

		first.commit(ROLE);

		expect(mountRole(ROLE_B).values.name).toBe('Helpdesk');
	});

	it('returns to the saved values and removes the edits on discard', () => {
		const form = mountProfile();
		Object.assign(form.values, { firstName: 'Grace', bio: 'New' });
		form.persist();

		const remounted = mountProfile();
		remounted.discard();

		expect(remounted.values).toEqual(SAVED);
		expect(remounted.restored).toBe(false);
		expect(mountProfile().values).toEqual(SAVED);
	});
});

describe('purgeFormEdits', () => {
	function keepEdits() {
		const form = mountProfile();
		Object.assign(form.values, { firstName: 'Grace', bio: 'New' });
		form.persist();
	}

	it('keeps the live edits of the signed-in user', () => {
		keepEdits();
		purgeFormEdits();
		purgeFormEdits('alice');

		expect(mountProfile().values).toMatchObject({ firstName: 'Grace', bio: 'New' });
	});

	it('removes the edits of any other user', () => {
		keepEdits();
		purgeFormEdits('bob');

		expect(mountProfile().values).toEqual(SAVED);
	});
});

it.each([
	['a pair with a non-string value', JSON.stringify([ROLE.name, 1])],
	['malformed JSON', '{not json']
])('ignores a stored edit that is %s', (_, edit) => {
	const form = mountRole();
	form.values.name = 'Helpdesk';
	form.persist();
	for (const [key, raw] of stored) {
		const draft = JSON.parse(raw) as { values: Record<string, string> };
		draft.values.name = edit;
		stored.set(key, JSON.stringify(draft));
	}

	expect(mountRole().values).toEqual(ROLE);
});
