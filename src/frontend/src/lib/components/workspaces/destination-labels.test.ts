import { expect, it } from 'vitest';
import { destinationLabels } from './destination-labels';

it('distinguishes equivalent names even if the last eight digits also match', () => {
	const a = '10000000-0000-0000-0000-000000000001';
	const b = '20000000-0000-0000-0000-000000000001';
	const c = '20000000-0000-0000-0000-000000000002';
	const d = '30000000-0000-0000-0000-000000000001';
	const labels = destinationLabels([
		{ tenantId: a, name: 'Pražská' },
		{ tenantId: b, name: 'PRAŽSKÁ' },
		{ tenantId: c, name: 'Pražská'.normalize('NFD') },
		{ tenantId: d, name: 'Olomouc' }
	]);
	expect([...labels]).toEqual([
		[a, a],
		[b, b],
		[c, '00000002']
	]);
});
