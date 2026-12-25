import { describe, expect, it, vi } from 'vitest';
import { load } from './+page.server';
import { MOCK_USER, createMockLoadEvent } from '../../../test-utils';

type LoadEvent = Parameters<typeof load>[0];

function mockLoadEvent(search = '', parentData: { user?: typeof MOCK_USER } = {}) {
	return createMockLoadEvent({
		route: { id: '/(public)/reset-password' },
		parent: vi.fn().mockResolvedValue(parentData),
		url: new URL(`http://localhost/reset-password${search}`)
	}) as LoadEvent;
}

describe('reset-password page server load', () => {
	it('returns the invitation data to a signed-in user instead of redirecting', async () => {
		const result = await load(mockLoadEvent('?token=abc&invited', { user: MOCK_USER }));

		expect(result).toEqual({ token: 'abc', invited: true, user: MOCK_USER });
	});

	it('returns the token of a plain reset link to an anonymous visitor', async () => {
		const result = await load(mockLoadEvent('?token=abc'));

		expect(result).toEqual({ token: 'abc', invited: false, user: null });
	});

	it('defaults to an empty token', async () => {
		const result = await load(mockLoadEvent());

		expect(result).toEqual({ token: '', invited: false, user: null });
	});
});
