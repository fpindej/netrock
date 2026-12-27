import { expect, it } from 'vitest';
import { createMockLoadEvent } from '../../../test-utils';
import { load } from './+page.server';

it('redirects an old bookmark home without selecting a workspace', () => {
	const event = createMockLoadEvent({ route: { id: '/(app)/assistant' } });
	expect(() => load(event as unknown as Parameters<typeof load>[0])).toThrow(
		expect.objectContaining({ status: 303, location: '/dashboard' })
	);
});
