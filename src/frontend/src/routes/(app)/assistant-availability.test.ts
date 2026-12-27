import { beforeEach, describe, expect, it, vi } from 'vitest';
import { MOCK_USER, createMockLoadEvent } from '../../test-utils';

const mockGet = vi.fn();
vi.mock('#lib/api', async (importOriginal) => {
	const actual = await importOriginal<typeof import('#lib/api')>();
	return {
		...actual,
		createApiClient: () => ({ GET: (...args: unknown[]) => mockGet(...args) })
	};
});

const { load } = await import('./+layout.server');

type LoadEvent = Parameters<typeof load>[0];

function mockLoadEvent(permissions: string[]) {
	return createMockLoadEvent({
		route: { id: '/(app)' },
		parent: vi.fn().mockResolvedValue({ user: { ...MOCK_USER, permissions } }),
		url: new URL('http://localhost/settings')
	}) as unknown as LoadEvent;
}

describe('assistant availability in the app layout', () => {
	beforeEach(() => {
		mockGet.mockReset();
	});

	it.each([[], ['assistant.use']].map((permissions) => ({ permissions })))(
		'does not request unscoped chat even with stale account grants $permissions',
		async ({ permissions }) => {
			mockGet.mockResolvedValue({ response: { ok: true }, data: [] });
			expect(await load(mockLoadEvent(permissions))).toMatchObject({ assistantAvailable: false });
			expect(mockGet).toHaveBeenCalledTimes(1);
			expect(mockGet).toHaveBeenCalledWith('/api/v1/account/workspaces');
		}
	);
});
