import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

vi.mock('#lib/api', () => ({
	browserClient: {
		GET: vi.fn(),
		POST: vi.fn()
	}
}));

vi.mock('#lib/components/ui/sonner', () => ({
	toast: {
		error: vi.fn()
	}
}));

vi.mock('#lib/paraglide/messages', () => ({
	oauth_challengeError: vi.fn(() => 'Challenge error')
}));

import { browserClient } from '#lib/api';
import { toast } from '#lib/components/ui/sonner';
import { startOAuthChallenge, startOAuthLink } from './oauth';

const mockGet = vi.mocked(browserClient.GET);
const mockPost = vi.mocked(browserClient.POST);

/** Stub window.location for Node test environment. */
function stubLocation(): { href: string } {
	const loc = { origin: 'https://app.test', href: '' };
	(globalThis as Record<string, unknown>).window = { location: loc };
	return loc;
}

describe('startOAuthChallenge', () => {
	let loc: { href: string };

	beforeEach(() => {
		vi.clearAllMocks();
		loc = stubLocation();
	});

	afterEach(() => {
		delete (globalThis as Record<string, unknown>).window;
	});

	it('returns true and redirects on successful challenge', async () => {
		const authUrl = 'https://accounts.google.com/o/oauth2/v2/auth?state=abc';
		mockPost.mockResolvedValue({
			response: new Response(null, { status: 200 }),
			data: { authorizationUrl: authUrl }
		} as never);

		const result = await startOAuthChallenge('Google');

		expect(result).toBe(true);
		expect(loc.href).toBe(authUrl);
		expect(toast.error).not.toHaveBeenCalled();
		expect(mockPost).toHaveBeenCalledWith('/api/auth/external/challenge', {
			body: { provider: 'Google', redirectUri: 'https://app.test/oauth/callback' }
		});
	});

	it('returns false and shows toast on non-OK response', async () => {
		mockPost.mockResolvedValue({
			response: new Response(null, { status: 400 }),
			data: undefined
		} as never);

		const result = await startOAuthChallenge('GitHub');

		expect(result).toBe(false);
		expect(toast.error).toHaveBeenCalledWith('Challenge error');
		expect(loc.href).toBe('');
	});

	it('returns false and shows toast on network error', async () => {
		mockPost.mockRejectedValue(new TypeError('Failed to fetch'));

		const result = await startOAuthChallenge('Google');

		expect(result).toBe(false);
		expect(toast.error).toHaveBeenCalledWith('Challenge error');
		expect(loc.href).toBe('');
	});

	it('returns false when response is OK but authorizationUrl is missing', async () => {
		mockPost.mockResolvedValue({
			response: new Response(null, { status: 200 }),
			data: {}
		} as never);

		const result = await startOAuthChallenge('Google');

		expect(result).toBe(false);
		expect(toast.error).toHaveBeenCalledWith('Challenge error');
	});
});

describe('startOAuthLink', () => {
	let loc: { href: string };

	beforeEach(() => {
		vi.clearAllMocks();
		loc = stubLocation();
	});

	afterEach(() => {
		delete (globalThis as Record<string, unknown>).window;
	});

	it('starts the challenge once the session is confirmed', async () => {
		const authUrl = 'https://accounts.google.com/o/oauth2/v2/auth?state=abc';
		mockGet.mockResolvedValue({ response: new Response(null, { status: 200 }) } as never);
		mockPost.mockResolvedValue({
			response: new Response(null, { status: 200 }),
			data: { authorizationUrl: authUrl }
		} as never);

		const result = await startOAuthLink('Google');

		expect(result).toBe(true);
		expect(mockGet).toHaveBeenCalledWith('/api/users/me');
		expect(loc.href).toBe(authUrl);
		expect(toast.error).not.toHaveBeenCalled();
	});

	it('does not start a challenge or show its own toast when the session is gone', async () => {
		mockGet.mockResolvedValue({ response: new Response(null, { status: 401 }) } as never);

		const result = await startOAuthLink('Google');

		expect(result).toBe(false);
		expect(mockPost).not.toHaveBeenCalled();
		expect(toast.error).not.toHaveBeenCalled();
		expect(loc.href).toBe('');
	});

	it('shows a toast when the session check returns another error', async () => {
		mockGet.mockResolvedValue({ response: new Response(null, { status: 503 }) } as never);

		const result = await startOAuthLink('Google');

		expect(result).toBe(false);
		expect(mockPost).not.toHaveBeenCalled();
		expect(toast.error).toHaveBeenCalledWith('Challenge error');
	});

	it('does not start a challenge when the session check fails', async () => {
		mockGet.mockRejectedValue(new TypeError('Failed to fetch'));

		const result = await startOAuthLink('Google');

		expect(result).toBe(false);
		expect(mockPost).not.toHaveBeenCalled();
		expect(toast.error).toHaveBeenCalledWith('Challenge error');
	});

	it('shows a single toast when the challenge itself fails', async () => {
		mockGet.mockResolvedValue({ response: new Response(null, { status: 200 }) } as never);
		mockPost.mockResolvedValue({ response: new Response(null, { status: 400 }) } as never);

		const result = await startOAuthLink('Google');

		expect(result).toBe(false);
		expect(toast.error).toHaveBeenCalledTimes(1);
	});
});
