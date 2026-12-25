import { describe, expect, it } from 'vitest';
import { load } from './+page.server';
import { createMockLoadEvent } from '../../../test-utils';

type LoadEvent = Parameters<typeof load>[0];

function mockLoadEvent(search = '') {
	return createMockLoadEvent({
		route: { id: '/(public)/verify-email' },
		url: new URL(`http://localhost/verify-email${search}`)
	}) as LoadEvent;
}

describe('verify-email page server load', () => {
	it('returns the token from the query', async () => {
		expect(await load(mockLoadEvent('?token=abc'))).toEqual({ token: 'abc' });
	});

	it('defaults to an empty token', async () => {
		expect(await load(mockLoadEvent())).toEqual({ token: '' });
	});
});
