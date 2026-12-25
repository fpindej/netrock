import { beforeEach, describe, expect, it, vi } from 'vitest';
import { toast } from '#lib/components/ui/sonner';
import { runAdminAction } from './admin-action';

const dialog = { focus: vi.fn() };
const setBusy = vi.fn();

const run = (request: Parameters<typeof runAdminAction>[0]) =>
	runAdminAction(request, {
		setBusy,
		getDialog: () => dialog,
		cooldown: { start: vi.fn() },
		fallback: 'Failed'
	});

beforeEach(() => {
	dialog.focus.mockReset();
	setBusy.mockReset();
	vi.spyOn(toast, 'error').mockReturnValue('');
});

describe('runAdminAction', () => {
	it.each([
		['failed', () => Promise.resolve({ response: new Response(null, { status: 500 }) })],
		['thrown', () => Promise.reject(new TypeError('Failed to fetch'))]
	])('returns focus to the dialog once a %s request has settled', async (_kind, request) => {
		dialog.focus.mockImplementation(() => expect(setBusy).toHaveBeenLastCalledWith(false));

		await expect(run(request)).resolves.toBe(false);
		expect(dialog.focus).toHaveBeenCalledOnce();
		expect(toast.error).toHaveBeenCalledExactlyOnceWith('Failed');
	});

	it('leaves focus alone after a successful request', async () => {
		await expect(run(() => Promise.resolve({ response: new Response(null) }))).resolves.toBe(true);
		expect(dialog.focus).not.toHaveBeenCalled();
	});
});
