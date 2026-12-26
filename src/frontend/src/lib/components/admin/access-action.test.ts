import { expect, it, vi } from 'vitest';
import { refreshAll } from '$app/navigation';
import { runAccessAction } from './access-action';

it.each(['admin_role_assign_failed', 'admin_role_remove_failed'])(
	'refreshes the role list after %s before allowing a retry',
	async (code) => {
		vi.mocked(refreshAll).mockClear();
		const result = await runAccessAction(
			async () => ({ response: new Response(null, { status: 400 }), error: { code } }),
			{ cooldown: { start: vi.fn() }, fallback: 'Failed' }
		);
		expect(result).toBe(false);
		expect(refreshAll).toHaveBeenCalledOnce();
	}
);

it.each([403, 404, 409, 412, 400, 500])('handles HTTP %i without a domain code', async (status) => {
	vi.mocked(refreshAll).mockClear();
	const onValidationError = vi.fn();
	const error = status === 400 ? { errors: { Email: ['Invalid'] } } : undefined;
	const result = await runAccessAction(
		async () => ({ response: new Response(null, { status }), error }),
		{
			cooldown: { start: vi.fn() },
			fallback: 'Failed',
			onValidationError
		}
	);
	expect(result).toBe(false);
	expect(refreshAll).toHaveBeenCalledTimes(status === 400 || status === 500 ? 0 : 1);
	expect(onValidationError).toHaveBeenCalledTimes(status === 400 ? 1 : 0);
});
