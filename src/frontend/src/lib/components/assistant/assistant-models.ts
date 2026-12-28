import * as m from '#lib/paraglide/messages';

import type { Selection } from './assistant-funding';
import type { AssistantStatus } from '#lib/types';

export type ModelOption = Omit<Selection, 'credentialRevision'>;

export function costlyModel(status: AssistantStatus, { provider, model }: ModelOption) {
	return (
		higherCost(model) ||
		[status.premiumModels, status.restrictedModels].some(
			(catalog) => catalog && Object.hasOwn(catalog, provider) && catalog[provider]?.includes(model)
		)
	);
}

export function sourceName(source: ModelOption['fundingSource']) {
	switch (source) {
		case 'Personal':
			return m.assistant_chat_personal();
		case 'Workspace':
			return m.assistant_chat_workspace();
		case 'Platform':
			return m.assistant_chat_platform();
	}
}

// Presentation only. Preserve unfamiliar deployment aliases verbatim.
export function modelName(model: string) {
	const claude = /^claude-(haiku|sonnet|opus)-(\d+)-(\d+)(?:-\d{8})?$/.exec(model);
	if (claude) {
		const family = claude[1]!;
		return `Claude ${family.charAt(0).toUpperCase()}${family.slice(1)} ${claude[2]}.${claude[3]}`;
	}
	const gpt = /^gpt-(\d+(?:\.\d+)?)(?:-(mini|nano))?(?:-\d{4}-\d{2}-\d{2})?$/.exec(model);
	return gpt ? `GPT-${gpt[1]}${gpt[2] ? ' ' + gpt[2] : ''}` : model;
}

export function higherCost(model: string) {
	return /^(?:gpt-5\.4(?:-\d{4}-\d{2}-\d{2})?|claude-(?:sonnet|opus)-\d+-\d+(?:-\d{8})?)$/.test(
		model
	);
}

export function defaultModel<T extends ModelOption>(
	choices: T[],
	preferred?: { provider?: string | null; model?: string | null },
	expensive: (choice: T) => boolean = (choice) => higherCost(choice.model)
) {
	const standard = choices.filter((choice) => !expensive(choice));
	for (const source of ['Platform', 'Workspace', 'Personal']) {
		const eligible = standard.filter((choice) => choice.fundingSource === source);
		if (!eligible.length) continue;
		return (
			eligible.find(
				(choice) =>
					choice.provider === preferred?.provider &&
					choice.model === preferred.model &&
					source !== 'Personal'
			) ??
			eligible.find((choice) =>
				/^(?:Claude Haiku 4\.5|GPT-5\.4 mini)$/.test(modelName(choice.model))
			) ??
			eligible[0]
		);
	}
}

export function modelGroups(choices: ModelOption[]) {
	const groups = new Map<
		string,
		{
			provider: string;
			source: ModelOption['fundingSource'];
			options: { name: string; id: string; index: number }[];
		}
	>();
	choices.forEach(({ provider, model, fundingSource }, index) => {
		const key = JSON.stringify([provider, fundingSource]);
		const group = groups.get(key) ?? { provider, source: fundingSource, options: [] };
		group.options.push({ id: model, name: modelName(model), index });
		groups.set(key, group);
	});
	return [...groups.values()]
		.sort((a, b) => a.provider.localeCompare(b.provider))
		.map((group) => ({
			...group,
			options: group.options.map((option) => ({
				...option,
				name: group.options.some((other) => other.id !== option.id && other.name === option.name)
					? option.name + ' · ' + option.id
					: option.name
			}))
		}));
}
