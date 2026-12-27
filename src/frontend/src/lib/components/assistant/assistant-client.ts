import { browserClient } from '#lib/api';
import type { components } from '#lib/api/v1';

/** Snapshot of the membership that opened this chat. No fallback on a failed workspace request. */
export type ChatWorkspace = { tenantId: string; expectedMembershipId: string };
const list = '/api/v1/assistant/conversations';
const detail = '/api/v1/assistant/conversations/{id}';
const history = '/api/v1/t/{tenantId}/assistant/history/{expectedMembershipId}';
const turn = '/api/v1/t/{tenantId}/assistant/history/{expectedMembershipId}/{id}';

export function conversations(workspace: ChatWorkspace | undefined, signal: AbortSignal) {
	const read = { signal, cache: 'no-store' as const };
	return {
		list: () =>
			workspace
				? browserClient.GET(history, { ...read, params: { path: workspace } })
				: browserClient.GET(list, read),
		create: () =>
			workspace
				? browserClient.POST(history, { signal, params: { path: workspace } })
				: browserClient.POST(list, { signal }),
		get: (id: string) =>
			workspace
				? browserClient.GET(turn, { ...read, params: { path: { ...workspace, id } } })
				: browserClient.GET(detail, { ...read, params: { path: { id } } }),
		remove: (id: string) =>
			workspace
				? browserClient.DELETE(turn, { params: { path: { ...workspace, id } }, signal })
				: browserClient.DELETE(detail, { params: { path: { id } }, signal }),
		rename: (id: string, title: string) =>
			workspace
				? browserClient.PATCH(turn, {
						params: { path: { ...workspace, id } },
						signal,
						body: { title }
					})
				: browserClient.PATCH(detail, { params: { path: { id } }, signal, body: { title } })
	};
}

export function personalKeys(workspace: ChatWorkspace | undefined, signal: AbortSignal) {
	return workspace
		? browserClient.GET('/api/v1/t/{tenantId}/assistant/personal-keys', {
				params: { path: { tenantId: workspace.tenantId } },
				signal,
				cache: 'no-store'
			})
		: browserClient.GET('/api/v1/assistant/personal-keys', { signal, cache: 'no-store' });
}

export function savePersonalKey(
	workspace: ChatWorkspace | undefined,
	body: components['schemas']['SaveAssistantPersonalKeyRequest'],
	signal: AbortSignal
) {
	return workspace
		? browserClient.PUT('/api/v1/t/{tenantId}/assistant/personal-keys', {
				params: { path: { tenantId: workspace.tenantId } },
				body: { ...body, expectedMembershipId: workspace.expectedMembershipId },
				signal
			})
		: browserClient.PUT('/api/v1/assistant/personal-keys', { body, signal });
}

export function testPersonalKey(
	workspace: ChatWorkspace | undefined,
	body: components['schemas']['AskForHelpRequest'],
	signal: AbortSignal
) {
	return workspace
		? browserClient.POST('/api/v1/t/{tenantId}/assistant/help', {
				params: { path: { tenantId: workspace.tenantId } },
				body: { ...body, expectedMembershipId: workspace.expectedMembershipId },
				signal
			})
		: browserClient.POST('/api/v1/assistant/help', { body, signal });
}

export function ask(
	workspace: ChatWorkspace | undefined,
	body: components['schemas']['AskForHelpRequest'],
	signal: AbortSignal
) {
	const stream = {
		headers: { Accept: 'application/x-ndjson' },
		parseAs: 'stream' as const,
		signal
	};
	return workspace
		? browserClient.POST('/api/v1/t/{tenantId}/assistant/help', {
				...stream,
				params: { path: { tenantId: workspace.tenantId } },
				body: { ...body, expectedMembershipId: workspace.expectedMembershipId }
			})
		: browserClient.POST('/api/v1/assistant/help', { ...stream, body });
}
