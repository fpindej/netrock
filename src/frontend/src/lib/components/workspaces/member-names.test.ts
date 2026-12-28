import { expect, it } from 'vitest';
import { memberNames } from './member-names';

const id = (n: string) => '00000000-0000-0000-0000-' + n.padStart(12, '0');

it('names members by email alone when it is unique on the page', () => {
	const { nameOf: name } = memberNames(
		[
			{ membershipId: id('1'), email: 'ada@example.com' },
			{ membershipId: id('2'), email: 'grace@example.com' }
		],
		'Member'
	);
	expect(name(id('1'))).toBe('ada@example.com');
	expect(name(id('2'))).toBe('grace@example.com');
});

it('adds a short reference to repeated and unavailable emails', () => {
	const { nameOf: name } = memberNames(
		[
			{ membershipId: id('a1'), email: 'e***@e***.com' },
			{ membershipId: id('a2'), email: 'E***@E***.COM' },
			{ membershipId: id('a3'), email: null },
			{ membershipId: id('a4'), email: 'ada@example.com' }
		],
		'Member'
	);
	expect(name(id('a1'))).toBe('e***@e***.com · 000000a1');
	expect(name(id('a2'))).toBe('E***@E***.COM · 000000a2');
	expect(name(id('a3'))).toBe('Member · 000000a3');
	expect(name(id('a4'))).toBe('ada@example.com');
});

it('falls back to the full reference when the short one is shared', () => {
	const a = '10000000-0000-0000-0000-000000000001';
	const b = '20000000-0000-0000-0000-000000000001';
	const { nameOf: name } = memberNames(
		[
			{ membershipId: a, email: null },
			{ membershipId: b, email: null }
		],
		'Member'
	);
	expect(name(a)).toBe('Member · ' + a);
	expect(name(b)).toBe('Member · ' + b);
	expect(name('30000000-0000-0000-0000-000000000001')).toBe(
		'Member · 30000000-0000-0000-0000-000000000001'
	);
});

it('names a member from another page by a short reference', () => {
	const { nameOf: name } = memberNames(
		[{ membershipId: id('1'), email: 'ada@example.com' }],
		'Member'
	);
	expect(name(id('ff'))).toBe('Member · 000000ff');
});
