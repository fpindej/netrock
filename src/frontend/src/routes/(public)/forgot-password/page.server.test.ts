import { describe, expect, it, vi } from 'vitest';
import { load } from './+page.server';
import { MOCK_USER, createMockLoadEvent } from '../../../test-utils';

type LoadEvent = Parameters<typeof load>[0];

function mockLoadEvent(user: typeof MOCK_USER | null) {
	return createMockLoadEvent({
		route: { id: '/(public)/forgot-password' },
		parent: vi.fn().mockResolvedValue({ user }),
		url: new URL('http://localhost/forgot-password')
	}) as LoadEvent;
}

describe('forgot-password page server load', () => {
	it('redirects a signed-in user to the dashboard', async () => {
		await expect(load(mockLoadEvent(MOCK_USER))).rejects.toMatchObject({
			status: 303,
			location: '/dashboard'
		});
	});

	it('lets an anonymous visitor through', async () => {
		await expect(load(mockLoadEvent(null))).resolves.toBeUndefined();
	});
});
