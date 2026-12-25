import { describe, expect, it } from 'vitest';
import { load } from './+page.server';
import { createMockLoadEvent } from '../../test-utils';

type LoadEvent = Parameters<typeof load>[0];

describe('app index page server load', () => {
	it('redirects permanently to the dashboard', async () => {
		const event = createMockLoadEvent({ route: { id: '/(app)' } }) as unknown as LoadEvent;

		await expect(load(event)).rejects.toMatchObject({ status: 301, location: '/dashboard' });
	});
});
