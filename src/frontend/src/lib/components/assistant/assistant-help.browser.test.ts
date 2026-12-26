import { beforeEach, describe, expect, it, vi, type MockInstance } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { browserClient } from '#lib/api';
import { AssistantHelp } from '#lib/components/assistant';

type PostResult = Awaited<ReturnType<typeof browserClient.POST>>;

/** The parts of the openapi-fetch request options these tests inspect. */
interface PostInit {
	body?: unknown;
	signal?: AbortSignal;
}

function postCall(mock: MockInstance<typeof browserClient.POST>, index: number) {
	const call = (mock.mock.calls as unknown as unknown[][])[index] ?? [];
	return { path: call[0], init: call[1] as PostInit | undefined };
}

function answered(answer: string, model = 'claude-test'): PostResult {
	return {
		data: { answer, model },
		error: undefined,
		response: new Response(null, { status: 200 })
	} as unknown as PostResult;
}

function failed(status: number, code: string): PostResult {
	return {
		data: undefined,
		error: { status, code, detail: 'English detail' },
		response: new Response(null, { status })
	} as unknown as PostResult;
}

describe('AssistantHelp', () => {
	let post: MockInstance<typeof browserClient.POST>;

	beforeEach(() => {
		post = vi.spyOn(browserClient, 'POST').mockRejectedValue(new Error('Unexpected POST'));
	});

	async function ask(screen: Awaited<ReturnType<typeof render>>, question: string) {
		await screen.getByLabelText('Your question').fill(question);
		await screen.getByRole('button', { name: 'Ask' }).click();
	}

	it('sends only the question, the locale and the page label', async () => {
		post.mockResolvedValue(answered('Open Settings.'));
		const screen = await render(AssistantHelp, { routeLabel: 'Settings' });

		await ask(screen, '  How do I enable 2FA?  ');

		await expect.element(screen.getByText('Open Settings.')).toBeInTheDocument();
		expect(post).toHaveBeenCalledOnce();
		const { path, init } = postCall(post, 0);
		expect(path).toBe('/api/v1/assistant/help');
		expect(init?.body).toEqual({
			question: 'How do I enable 2FA?',
			locale: 'en',
			routeLabel: 'Settings'
		});
	});

	it('drops the page label once the user removes it', async () => {
		post.mockResolvedValue(answered('ok'));
		const screen = await render(AssistantHelp, { routeLabel: 'Settings' });

		await screen.getByRole('button', { name: 'Do not send the page name' }).click();
		await expect.element(screen.getByText('Page: Settings')).not.toBeInTheDocument();
		await ask(screen, 'Question');

		await expect.element(screen.getByText('ok', { exact: true })).toBeInTheDocument();
		expect(postCall(post, 0).init?.body).toEqual({
			question: 'Question',
			locale: 'en',
			routeLabel: null
		});
	});

	it('renders the answer as text with model attribution', async () => {
		post.mockResolvedValue(answered('<img src=x onerror=alert(1)> **bold**', 'claude-opus-5-6'));
		const screen = await render(AssistantHelp, {});

		await ask(screen, 'Question');

		const answer = screen.getByText('<img src=x onerror=alert(1)> **bold**');
		await expect.element(answer).toBeInTheDocument();
		expect(answer.element().querySelector('img')).toBeNull();
		await expect
			.element(screen.getByText('Answered by claude-opus-5-6.', { exact: false }))
			.toBeInTheDocument();
	});

	it('explains a provider failure by its code', async () => {
		post.mockResolvedValue(failed(424, 'assistant_provider_timeout'));
		const screen = await render(AssistantHelp, {});

		await ask(screen, 'Question');

		await expect
			.element(screen.getByText('The assistant took too long to answer. Please try again.'))
			.toBeInTheDocument();
	});

	it('cancels a pending question', async () => {
		post.mockImplementation((...args: unknown[]) => {
			const signal = (args[1] as PostInit | undefined)?.signal;
			return new Promise((_resolve, reject) => {
				signal?.addEventListener('abort', () => reject(new DOMException('Aborted', 'AbortError')));
			});
		});
		const screen = await render(AssistantHelp, {});

		await ask(screen, 'Question');
		await screen.getByRole('button', { name: 'Cancel' }).click();

		await expect
			.element(screen.getByText('Question cancelled. Nothing was answered.'))
			.toBeInTheDocument();
		await expect.element(screen.getByRole('button', { name: 'Ask' })).toBeEnabled();
	});

	it('keeps Ask disabled until there is a question', async () => {
		const screen = await render(AssistantHelp, {});

		await expect.element(screen.getByRole('button', { name: 'Ask' })).toBeDisabled();
		await screen.getByLabelText('Your question').fill('   ');
		await expect.element(screen.getByRole('button', { name: 'Ask' })).toBeDisabled();
	});
});
