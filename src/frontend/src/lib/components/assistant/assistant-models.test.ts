import { expect, it } from 'vitest';
import { defaultModel, modelGroups, modelName, type ModelOption } from './assistant-models';

const haiku = 'claude-haiku-4-5-20251001';
function choice(
	model: string,
	fundingSource: ModelOption['fundingSource'] = 'Personal'
): ModelOption {
	return { provider: 'Anthropic', model, fundingSource };
}

it('prefers a standard personal option over an expensive deployment suggestion', () => {
	const basic = choice(haiku);
	const premium = choice('claude-opus-4-6', 'Platform');
	expect(defaultModel([premium, choice('claude-sonnet-4-6'), basic], premium)).toBe(basic);
	expect(defaultModel([premium])).toBeUndefined();
	expect(defaultModel([])).toBeUndefined();
});

it('does not let a custom premium model or a personal suggestion displace an eligible shared choice', () => {
	const shared = choice('Gateway', 'Workspace');
	const premium = choice('expensive alias', 'Workspace');
	expect(defaultModel([choice(haiku), premium, shared], premium, (x) => x === premium)).toBe(
		shared
	);
	expect(defaultModel([premium], premium, (x) => x === premium)).toBeUndefined();
});

it('keeps exact request IDs and disambiguates releases only when necessary', () => {
	expect(modelName(haiku)).toBe('Claude Haiku 4.5');
	expect(modelName('gpt-5.4-mini')).toBe('GPT-5.4 mini');
	expect(modelName('custom.model/4-20260202')).toBe('custom.model/4-20260202');
	const groups = modelGroups([
		choice(haiku),
		choice('claude-haiku-4-5-20260701'),
		choice(haiku, 'Platform')
	]);
	expect(groups).toHaveLength(2);
	expect(groups[0]?.options[0]).toMatchObject({
		name: 'Claude Haiku 4.5 · ' + haiku,
		id: haiku,
		index: 0
	});
	expect(groups[1]?.options[0]?.name).toBe('Claude Haiku 4.5');
});
