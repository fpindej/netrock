import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createRecoveryCodes } from '#lib/state';

const CODES = ['AAAAA-11111', 'BBBBB-22222'];

function shown() {
	const recovery = createRecoveryCodes();
	recovery.show(CODES);
	return recovery;
}

describe('createRecoveryCodes', () => {
	beforeEach(() => {
		vi.useFakeTimers();
	});

	afterEach(() => {
		vi.useRealTimers();
		vi.unstubAllGlobals();
	});

	it('starts with nothing to show and counts new codes as not saved', () => {
		expect(createRecoveryCodes().visible).toBe(false);

		const recovery = shown();
		expect(recovery.visible).toBe(true);
		expect(recovery.saved).toBe(false);
	});

	it('is saved after a copy, one code per line, and stays saved', async () => {
		const writeText = vi.fn().mockResolvedValue(undefined);
		vi.stubGlobal('navigator', { clipboard: { writeText } });
		const recovery = shown();

		await recovery.copy();
		vi.runAllTimers();

		expect(writeText).toHaveBeenCalledExactlyOnceWith('AAAAA-11111\nBBBBB-22222');
		expect(recovery.saved).toBe(true);
	});

	it('ignores a copy that finishes after the codes are replaced', async () => {
		vi.stubGlobal('navigator', { clipboard: { writeText: vi.fn().mockResolvedValue(undefined) } });
		const recovery = shown();
		const copying = recovery.copy();
		recovery.show(['CCCCC-33333']);
		await copying;
		expect(recovery.saved).toBe(false);
	});

	it('is not saved when the clipboard refuses', async () => {
		const writeText = vi.fn().mockRejectedValue(new Error('denied'));
		vi.stubGlobal('navigator', { clipboard: { writeText } });
		const recovery = shown();

		await expect(recovery.copy()).rejects.toThrow('denied');
		expect(recovery.saved).toBe(false);
	});

	it('is saved after a download of a text file, and releases the blob', async () => {
		const link = { href: '', download: '', click: vi.fn() };
		vi.stubGlobal('document', { createElement: () => link });
		const create = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:codes');
		const revoke = vi.spyOn(URL, 'revokeObjectURL').mockReturnValue(undefined);
		const recovery = shown();

		recovery.download();

		expect(link).toMatchObject({ href: 'blob:codes', download: 'recovery-codes.txt' });
		expect(link.click).toHaveBeenCalledOnce();
		expect(await (create.mock.calls[0]?.[0] as Blob).text()).toBe('AAAAA-11111\nBBBBB-22222\n');
		expect(recovery.saved).toBe(true);

		vi.runAllTimers();
		expect(revoke).toHaveBeenCalledExactlyOnceWith('blob:codes');
	});

	it('is saved while the user confirms it', () => {
		const recovery = shown();

		recovery.confirmed = true;
		expect(recovery.saved).toBe(true);
		recovery.confirmed = false;
		expect(recovery.saved).toBe(false);
	});

	it('asks again for a new set of codes and forgets them on clear', () => {
		const recovery = shown();
		recovery.confirmed = true;

		recovery.show(['CCCCC-33333']);
		expect(recovery.saved).toBe(false);

		recovery.clear();
		expect(recovery.codes).toEqual([]);
		expect(recovery.visible).toBe(false);
	});
});
