import { describe, expect, it, vi } from 'vitest';
import { goto } from '$app/navigation';
import { goToLoginWithEmail } from './login-handoff.ts';

describe('goToLoginWithEmail', () => {
	it('opens the login page with the email in page state, not in the URL', async () => {
		await goToLoginWithEmail('user+tag@example.com');

		expect(vi.mocked(goto)).toHaveBeenCalledExactlyOnceWith('/login', {
			state: { loginEmail: 'user+tag@example.com' }
		});
	});
});
