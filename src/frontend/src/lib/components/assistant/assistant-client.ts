import { browserClient } from '#lib/api';
import type { components } from '#lib/api/v1';

/** Snapshot of the membership that opened this chat. No fallback on a failed workspace request. */
export type ChatWorkspace = { tenantId: string; expectedMembershipId: string };
type Question = Omit<components['schemas']['AskWorkspaceAssistantRequest'], 'expectedMembershipId'>;

const history = '/api/v1/t/{tenantId}/assistant/history/{expectedMembershipId}';
const turn = '/api/v1/t/{tenantId}/assistant/history/{expectedMembershipId}/{id}';

export function conversations(workspace: ChatWorkspace, signal: AbortSignal) {
	const read = { signal, cache: 'no-store' as const };
	const params = { path: workspace };
	const item = (id: string) => ({ path: { ...workspace, id } });
	return {
		list: () => browserClient.GET(history, { ...read, params }),
		create: () => browserClient.POST(history, { signal, params }),
		get: (id: string) => browserClient.GET(turn, { ...read, params: item(id) }),
		remove: (id: string) => browserClient.DELETE(turn, { params: item(id), signal }),
		rename: (id: string, title: string) =>
			browserClient.PATCH(turn, { params: item(id), signal, body: { title } })
	};
}

/** Account settings can still list saved keys for revocation after loss of workspace access. */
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
	workspace: ChatWorkspace,
	body: Omit<components['schemas']['SaveWorkspacePersonalKeyRequest'], 'expectedMembershipId'>,
	signal: AbortSignal
) {
	return browserClient.PUT('/api/v1/t/{tenantId}/assistant/personal-keys', {
		params: { path: { tenantId: workspace.tenantId } },
		body: { ...body, expectedMembershipId: workspace.expectedMembershipId },
		signal
	});
}

function prompt(workspace: ChatWorkspace, body: Question, signal: AbortSignal) {
	return {
		params: { path: { tenantId: workspace.tenantId } },
		body: { ...body, expectedMembershipId: workspace.expectedMembershipId },
		signal
	};
}

export function testPersonalKey(workspace: ChatWorkspace, body: Question, signal: AbortSignal) {
	return browserClient.POST('/api/v1/t/{tenantId}/assistant/help', prompt(workspace, body, signal));
}

export function ask(workspace: ChatWorkspace, body: Question, signal: AbortSignal) {
	return browserClient.POST('/api/v1/t/{tenantId}/assistant/help', {
		...prompt(workspace, body, signal),
		headers: { Accept: 'application/x-ndjson' },
		parseAs: 'stream'
	});
}
