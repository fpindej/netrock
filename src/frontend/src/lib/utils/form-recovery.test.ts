import { expect, it, vi } from 'vitest';

vi.mock('$app/env', () => ({ browser: false }));

it('keeps nothing in module memory on the server, which serves every visitor', async () => {
	const { loadFormEdits, saveFormEdits } = await import('./form-recovery');
	const scope = { userId: 'alice' };

	saveFormEdits('profile', scope, { bio: { base: '', value: 'New' } });

	expect(loadFormEdits('profile', scope)).toEqual({});
});
