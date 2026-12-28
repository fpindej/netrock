import { beforeEach, describe, expect, it, vi, type MockInstance } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { userEvent } from 'vitest/browser';
import { browserClient } from '#lib/api';
import { workspace } from './test-fixtures/workspace';
import { AssistantHelp } from '#lib/components/assistant';

const platform = {
	provider: 'Gateway',
	model: 'Atlas',
	fundingSource: 'Platform',
	credentialRevision: '00000000-0000-0000-0000-000000000001'
};
const status = {
	membershipId: workspace.expectedMembershipId,
	isAvailable: true,
	provider: platform.provider,
	model: platform.model,
	platformKeyRevisions: {
		Gateway: platform.credentialRevision,
		OpenAI: platform.credentialRevision
	},
	models: { Gateway: ['Atlas'] },
	usedToday: 0,
	sharedLimitReached: false,
	userLimit: 20,
	historyEnabled: false
};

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
	return streaming(
		new Response(JSON.stringify({ delta: answer }) + '\n' + JSON.stringify({ model }) + '\n')
	);
}

function streaming(response: Response): PostResult {
	return { data: response.body, error: undefined, response } as unknown as PostResult;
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

	it('scopes the question to the membership and sends a generic label without the workspace name', async () => {
		post.mockResolvedValue(answered('Open Settings.'));
		const screen = await render(AssistantHelp, {
			workspace,
			status,
			routeLabel: 'Workspace',
			workspaceLabel: 'North Studio'
		});

		await ask(screen, '  How do I enable 2FA?  ');

		await expect.element(screen.getByText('Open Settings.')).toBeInTheDocument();
		expect(post).toHaveBeenCalledOnce();
		const { path, init } = postCall(post, 0);
		expect(path).toBe('/api/v1/t/{tenantId}/assistant/help');
		expect(init).toMatchObject({ params: { path: { tenantId: workspace.tenantId } } });
		expect(init?.body).toEqual({
			...platform,
			expectedMembershipId: workspace.expectedMembershipId,
			question: 'How do I enable 2FA?',
			locale: 'en',
			routeLabel: 'Workspace'
		});
	});

	it('drops the page label once the user removes it', async () => {
		post.mockResolvedValue(answered('ok'));
		const screen = await render(AssistantHelp, {
			workspace,
			status,
			routeLabel: 'Workspace',
			workspaceLabel: 'North Studio'
		});

		await screen.getByRole('button', { name: /AI replies via/ }).click();
		await screen.getByRole('button', { name: 'Do not send the page name' }).click();
		await expect
			.element(screen.getByText('Page sent with your question: Workspace'))
			.not.toBeInTheDocument();
		await ask(screen, 'Question');

		await expect.element(screen.getByText('ok', { exact: true })).toBeInTheDocument();
		expect(postCall(post, 0).init?.body).toEqual({
			...platform,
			expectedMembershipId: workspace.expectedMembershipId,
			question: 'Question',
			locale: 'en',
			routeLabel: null
		});
	});

	it('renders the answer as text with model attribution', async () => {
		post.mockResolvedValue(answered('<img src=x onerror=alert(1)> **bold**', 'claude-opus-5-6'));
		const screen = await render(AssistantHelp, { status, workspace });

		await ask(screen, 'Question');

		const answer = screen.getByText('<img src=x onerror=alert(1)> **bold**');
		await expect.element(answer).toBeInTheDocument();
		expect(answer.element().querySelector('img')).toBeNull();
		await expect
			.element(screen.getByText('Answered by Claude Opus 5.6.', { exact: false }))
			.toBeInTheDocument();
	});

	it('renders split UTF-8 before completion and commits only on model attribution', async () => {
		const stream = new TransformStream<Uint8Array>();
		const writer = stream.writable.getWriter();
		post.mockResolvedValue(streaming(new Response(stream.readable)));
		const screen = await render(AssistantHelp, { status, workspace });
		await ask(screen, 'Question');
		expect(postCall(post, 0).init).toMatchObject({
			headers: { Accept: 'application/x-ndjson' },
			parseAs: 'stream'
		});
		const bytes = new TextEncoder().encode('{"delta":"Část"}\n{"delta":" dvě"}\n');
		await writer.write(bytes.slice(0, 11));
		await writer.write(bytes.slice(11));
		await expect.element(screen.getByText('Část dvě')).toBeInTheDocument();
		await expect.element(screen.getByRole('button', { name: 'Cancel' })).toBeEnabled();
		await writer.write(new TextEncoder().encode('{"model":"reported"}\n'));
		await expect
			.element(screen.getByText('Answered by reported.', { exact: false }))
			.toBeInTheDocument();
	});

	it('drops provisional text when cancelled mid-answer', async () => {
		const stream = new TransformStream<Uint8Array>();
		const writer = stream.writable.getWriter();
		post.mockResolvedValue(streaming(new Response(stream.readable)));
		const screen = await render(AssistantHelp, { status, workspace });
		await ask(screen, 'Question');
		await writer.write(new TextEncoder().encode('{"delta":"Partial"}\n'));
		await expect.element(screen.getByText('Partial')).toBeInTheDocument();
		await screen.getByRole('button', { name: 'Cancel' }).click();
		await expect.element(screen.getByText('Partial')).not.toBeInTheDocument();
		expect(postCall(post, 0).init?.signal?.aborted).toBe(true);
	});

	it.each(['', '{"code":"assistant_provider_timeout"}\n'])(
		'discards an incomplete or failed stream %s',
		async (end) => {
			post.mockResolvedValue(streaming(new Response('{"delta":"Partial"}\n' + end)));
			const screen = await render(AssistantHelp, { status, workspace });
			await ask(screen, 'Question');
			await expect.element(screen.getByRole('button', { name: 'Try again' })).toBeInTheDocument();
			await expect.element(screen.getByText('Partial')).not.toBeInTheDocument();
		}
	);

	it('revokes access on a mid-stream switch-off', async () => {
		const onDenied = vi.fn();
		post.mockResolvedValue(
			streaming(new Response('{"delta":"Partial"}\n{"code":"assistant_not_available"}\n'))
		);
		const screen = await render(AssistantHelp, { status, workspace, onDenied });
		await ask(screen, 'Question');
		await vi.waitFor(() => expect(onDenied).toHaveBeenCalledOnce());
		await expect.element(screen.getByText('Partial')).not.toBeInTheDocument();
	});

	it('explains a provider failure by its code', async () => {
		post.mockResolvedValue(failed(424, 'assistant_provider_timeout'));
		const screen = await render(AssistantHelp, { status, workspace });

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
		const screen = await render(AssistantHelp, { status, workspace });

		await ask(screen, 'Question');
		await screen.getByRole('button', { name: 'Cancel' }).click();

		await expect
			.element(screen.getByText('Question cancelled. Nothing was answered.'))
			.toBeInTheDocument();
		await expect.element(screen.getByRole('button', { name: 'Ask' })).toBeEnabled();
	});

	it('asks a suggested question with one click', async () => {
		post.mockResolvedValue(answered('Open Settings.'));
		const screen = await render(AssistantHelp, { status, workspace, routeLabel: 'Workspace' });

		await screen.getByRole('button', { name: 'How do I change my password?' }).click();

		await expect.element(screen.getByText('Open Settings.')).toBeInTheDocument();
		expect(postCall(post, 0).init?.body).toEqual({
			...platform,
			expectedMembershipId: workspace.expectedMembershipId,
			question: 'How do I change my password?',
			locale: 'en',
			routeLabel: 'Workspace'
		});
	});

	it('sends with Enter and keeps Shift+Enter for a new line', async () => {
		post.mockResolvedValue(answered('ok'));
		const screen = await render(AssistantHelp, { status, workspace });
		const input = screen.getByLabelText('Your question');

		await input.fill('First line');
		await userEvent.keyboard('{Shift>}{Enter}{/Shift}');
		expect(post).not.toHaveBeenCalled();
		await userEvent.keyboard('{Enter}');

		await expect.element(screen.getByText('ok', { exact: true })).toBeInTheDocument();
		expect(post).toHaveBeenCalledOnce();
	});

	it('shows a close button only when the host can close it', async () => {
		const onClose = vi.fn();
		const closable = await render(AssistantHelp, { status, workspace, onClose });

		await closable.getByRole('button', { name: 'Close assistant' }).click();
		expect(onClose).toHaveBeenCalledOnce();
		closable.unmount();

		const inline = await render(AssistantHelp, { status, workspace });
		await expect.element(inline.getByRole('heading', { name: 'Assistant' })).toBeInTheDocument();
		await expect
			.element(inline.getByRole('button', { name: 'Close assistant' }))
			.not.toBeInTheDocument();
	});

	it('keeps Ask disabled until there is a question', async () => {
		const screen = await render(AssistantHelp, { status, workspace });

		await expect.element(screen.getByRole('button', { name: 'Ask' })).toBeDisabled();
		await screen.getByLabelText('Your question').fill('   ');
		await expect.element(screen.getByRole('button', { name: 'Ask' })).toBeDisabled();
	});

	it('retries with the submitted context after a label change and keeps earlier answers', async () => {
		post
			.mockResolvedValueOnce(failed(424, 'assistant_provider_timeout'))
			.mockResolvedValueOnce(answered('First answer'))
			.mockResolvedValueOnce(answered('Second answer'));
		const screen = await render(AssistantHelp, { status, workspace, routeLabel: 'Workspace' });
		await ask(screen, 'First');
		await screen.rerender({ routeLabel: 'Pracovní prostor' });
		await screen.getByRole('button', { name: 'Try again' }).click();
		await expect.element(screen.getByText('First answer')).toBeInTheDocument();
		expect(postCall(post, 1).init?.body).toEqual({
			...platform,
			expectedMembershipId: workspace.expectedMembershipId,
			question: 'First',
			locale: 'en',
			routeLabel: 'Workspace'
		});
		await ask(screen, 'Second');
		expect(postCall(post, 2).init?.body).toEqual({
			...platform,
			expectedMembershipId: workspace.expectedMembershipId,
			question: 'Second',
			locale: 'en',
			routeLabel: 'Pracovní prostor'
		});
		await expect.element(screen.getByText('Second answer')).toBeInTheDocument();
		await expect.element(screen.getByText('First answer')).toBeInTheDocument();
	});

	it('omits the old workspace label on retry from an account page', async () => {
		post
			.mockResolvedValueOnce(failed(424, 'assistant_provider_timeout'))
			.mockResolvedValueOnce(answered('Recovered'));
		const screen = await render(AssistantHelp, { status, workspace, routeLabel: 'Workspace' });
		await ask(screen, 'First');
		await screen.rerender({ routeLabel: undefined });
		await screen.getByRole('button', { name: 'Try again' }).click();
		await expect.element(screen.getByText('Recovered')).toBeVisible();
		expect(postCall(post, 1).init?.body).toMatchObject({ routeLabel: null });
	});

	it('ignores a late answer after cancellation', async () => {
		const late = Promise.withResolvers<PostResult>();
		post.mockReturnValueOnce(late.promise);
		const screen = await render(AssistantHelp, { status, workspace });
		await ask(screen, 'Question');
		await screen.getByRole('button', { name: 'Cancel' }).click();
		late.resolve(answered('Late answer'));
		await expect.element(screen.getByText('Late answer')).not.toBeInTheDocument();
		await expect
			.element(screen.getByText('Question cancelled. Nothing was answered.'))
			.toBeInTheDocument();
	});

	it('warns about a higher-cost selection before sending and clears the warning for mini', async () => {
		const screen = await render(AssistantHelp, {
			workspace,
			status: {
				platformKeyRevisions: {
					Gateway: platform.credentialRevision,
					OpenAI: platform.credentialRevision
				},
				membershipId: workspace.expectedMembershipId,
				isAvailable: true,
				provider: 'OpenAI',
				model: 'gpt-5.4-mini',
				models: { OpenAI: ['gpt-5.4-mini', 'gpt-5.4'] },
				usedToday: 0,
				sharedLimitReached: false,
				userLimit: 20,
				historyEnabled: false
			}
		});
		const picker = screen.getByRole('combobox', { name: 'Model' });
		const warning = picker.getByText(/Higher cost/);
		await expect.element(warning).not.toBeInTheDocument();
		await picker.click();
		await screen.getByRole('option', { name: /Higher cost/ }).click();
		await expect.element(warning).toBeVisible();
		await picker.click();
		await screen.getByRole('option', { name: /mini/ }).click();
		await expect.element(warning).not.toBeInTheDocument();
		expect(post).not.toHaveBeenCalled();
	});
});
