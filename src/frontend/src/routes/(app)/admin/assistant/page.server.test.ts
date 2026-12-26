import { beforeEach, describe, expect, it, vi } from 'vitest';
import { isHttpError, isRedirect } from '@sveltejs/kit';
import { MOCK_USER, createMockLoadEvent } from '../../../../test-utils';

const mockGet = vi.fn();
vi.mock('#lib/api', async (importOriginal) => {
	const actual = await importOriginal<typeof import('#lib/api')>();
	return {
		...actual,
		createApiClient: () => ({ GET: (...args: unknown[]) => mockGet(...args) })
	};
});

const { load } = await import('./+page.server');

type LoadEvent = Parameters<typeof load>[0];

const SETTINGS = {
	isEnabled: false,
	availability: 'TurnedOff',
	model: 'claude-test',
	updatedAt: null
};

function mockLoadEvent(permissions: string[]) {
	return createMockLoadEvent({
		route: { id: '/(app)/admin/assistant' },
		parent: vi.fn().mockResolvedValue({ user: { ...MOCK_USER, permissions } }),
		url: new URL('http://localhost/admin/assistant')
	}) as unknown as LoadEvent;
}

function mockApi(status: number, empty = false) {
	const ok = status >= 200 && status < 300;
	mockGet.mockResolvedValue({
		response: { ok, status },
		data: ok && !empty ? SETTINGS : undefined,
		error: ok ? undefined : { title: 'Failed' }
	});
}

async function failedStatus(): Promise<number | undefined> {
	try {
		await load(mockLoadEvent(['assistant_settings.manage']));
		expect.fail('Expected an error to be thrown');
	} catch (e) {
		expect(isHttpError(e)).toBe(true);
		return isHttpError(e) ? e.status : undefined;
	}
}

describe('admin assistant page server load', () => {
	beforeEach(() => {
		mockGet.mockReset();
	});

	it('redirects a caller with only assistant.use to the dashboard', async () => {
		mockApi(200);
		try {
			await load(mockLoadEvent(['assistant.use']));
			expect.fail('Expected redirect to be thrown');
		} catch (e) {
			expect(isRedirect(e)).toBe(true);
		}
		expect(mockGet).not.toHaveBeenCalled();
	});

	it('loads the settings', async () => {
		mockApi(200);

		expect(await load(mockLoadEvent(['assistant_settings.manage']))).toEqual({
			settings: SETTINGS
		});
		expect(mockGet).toHaveBeenCalledWith('/api/v1/admin/assistant');
	});

	it('keeps the backend status on failure', async () => {
		mockApi(403);

		expect(await failedStatus()).toBe(403);
	});

	it('fails with 500 on an ok response without a body', async () => {
		mockApi(200, true);

		expect(await failedStatus()).toBe(500);
	});
});
