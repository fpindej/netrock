import type { components } from '#lib/api/v1';
import type { AssistantConversation, AssistantStatus } from '#lib/types';

export interface Selection {
	provider: string;
	model: string;
	fundingSource: components['schemas']['AssistantFundingSource'];
	credentialRevision: string;
}

export function fundingChoices(status: AssistantStatus, personal: Record<string, string>) {
	const rows: Selection[] = [];
	function add(
		fundingSource: Selection['fundingSource'],
		catalog: AssistantStatus['models'],
		keys?: Record<string, string> | null
	) {
		for (const [provider, models] of Object.entries(catalog ?? {})) {
			const credentialRevision = keys && Object.hasOwn(keys, provider) ? keys[provider] : undefined;
			if (credentialRevision)
				for (const model of models)
					rows.push({ provider, model, fundingSource, credentialRevision });
		}
	}
	add('Platform', status.models, status.platformKeyRevisions);
	add('Workspace', status.workspaceModels, status.workspaceKeyRevisions);
	add('Personal', status.personalModels, personal);
	return rows;
}

/** Never default a new conversation to a member's or workspace's account. */
export function platformDefault(status: AssistantStatus, choices: Selection[]) {
	if (choices.some((choice) => choice.fundingSource !== 'Platform')) return;
	return choices.find(
		(choice) => choice.provider === status.provider && choice.model === status.model
	);
}

export function sameSelection(choice: Selection, selected?: Partial<Selection>) {
	return (
		choice.provider === selected?.provider &&
		choice.model === selected.model &&
		choice.fundingSource === selected.fundingSource &&
		choice.credentialRevision === selected.credentialRevision
	);
}

export type ChatBinding = Pick<
	AssistantConversation,
	'provider' | 'model' | 'fundingSource' | 'credentialRevision' | 'personal'
>;

/** Only an exact source and destination may be offered, even if the same model appears three times. */
export function conversationChoice(chat: ChatBinding, choices: Selection[]) {
	const source = chat.fundingSource ?? (chat.personal ? 'Personal' : 'Platform');
	return choices.find(
		(choice) =>
			choice.provider === chat.provider &&
			choice.model === chat.model &&
			choice.fundingSource === source
	);
}
