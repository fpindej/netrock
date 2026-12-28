import { expect, it } from 'vitest';
import { destinationLabels, headerName, headerReference } from './destination-labels';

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
	expect(headerReference(a, labels)).not.toBe(headerReference(b, labels));
	expect(headerReference(c, labels)).toBe('0002');
	expect(headerReference(d, labels)).toBeUndefined();
	expect([...labels]).toEqual([
		[a, a],
		[b, b],
		[c, '00000002']
	]);
});

it('shortens an exact brand prefix only for an unambiguous name', () => {
	const named = { tenantId: 'a', name: 'Studio · Prague' };
	const other = { tenantId: 'b', name: 'Studio · Brno' };
	expect(headerName(named.name, 'Studio', [named, other])).toBe('Prague');
	for (const name of ['Prague', 'PRAGUE', named.name]) {
		expect(headerName(named.name, 'Studio', [named, { ...other, name }])).toBe(named.name);
	}
	expect(headerName(named.name, 'Stud', [named])).toBe(named.name);
	expect(headerName(named.name, 'Studio', [])).toBe(named.name);
});
