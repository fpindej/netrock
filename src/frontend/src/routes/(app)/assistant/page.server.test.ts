import { expect, it, vi } from 'vitest';
import { createMockLoadEvent } from '../../../test-utils';
import { load } from './+page.server';

function event(assistantAvailable: boolean) {
	return createMockLoadEvent({
		route: { id: '/(app)/assistant' },
		parent: vi.fn().mockResolvedValue({ assistantAvailable })
	}) as unknown as Parameters<typeof load>[0];
}

it('redirects a direct visit without effective access', async () => {
	await expect(load(event(false))).rejects.toMatchObject({ status: 303, location: '/dashboard' });
});

it('allows expansion when the layout verified access', async () => {
	await expect(load(event(true))).resolves.toBeUndefined();
});
