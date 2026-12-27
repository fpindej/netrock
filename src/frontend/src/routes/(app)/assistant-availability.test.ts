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

function mockStatus(status: number, isAvailable: boolean) {
	const ok = status >= 200 && status < 300;
	mockGet.mockResolvedValue({
		response: { ok, status },
		data: ok ? { isAvailable, model: isAvailable ? 'claude-test' : null } : undefined
	});
}

describe('assistant availability in the app layout', () => {
	beforeEach(() => {
		mockGet.mockReset();
	});

	it('loads only the account directory and hides the assistant without assistant.use', async () => {
		mockStatus(200, true);

		expect(await load(mockLoadEvent([]))).toMatchObject({ assistantAvailable: false });
		expect(mockGet.mock.calls).toEqual([['/api/v1/account/workspaces']]);
	});

	it('shows the assistant when the API reports it available', async () => {
		mockStatus(200, true);

		expect(await load(mockLoadEvent(['assistant.use']))).toMatchObject({
			assistantAvailable: true
		});
		expect(mockGet).toHaveBeenCalledWith('/api/v1/assistant/status');
	});

	it('hides the assistant when it is turned off or unconfigured', async () => {
		mockStatus(200, false);

		expect(await load(mockLoadEvent(['assistant.use']))).toMatchObject({
			assistantAvailable: false
		});
	});

	it.each([403, 500])(
		'hides the assistant when the status request fails with %i',
		async (status) => {
			mockStatus(status, true);

			expect(await load(mockLoadEvent(['assistant.use']))).toMatchObject({
				assistantAvailable: false
			});
		}
	);

	it('hides the assistant when the status request throws', async () => {
		mockGet.mockRejectedValue(new Error('network'));

		expect(await load(mockLoadEvent(['assistant.use']))).toMatchObject({
			assistantAvailable: false
		});
	});
});
