import { describe, expect, it } from 'vitest';
import {
	AUDIT_LOG_PAGE_SIZE,
	EMPTY_AUDIT_LOG_FILTERS,
	hasAuditLogFilters,
	isCalendarDay,
	isGuid,
	isRangeReversed,
	parseAuditLogParams,
	toAuditLogQuery,
	toAuditLogSearch,
	type AuditLogFilters
} from './audit-log';

const ACTOR = '3f2504e0-4f89-11d3-9a0c-0305e82c3301';
const TARGET = 'a1b2c3d4-0000-4000-8000-000000000001';

const FULL: AuditLogFilters = {
	actor: ACTOR,
	action: 'AdminSetRolePermissions',
	targetType: 'Role',
	targetId: TARGET,
	from: '2026-01-01',
	to: '2026-01-31'
};

describe('isGuid', () => {
	it.each([ACTOR, ACTOR.toUpperCase()])('accepts %s', (value) => {
		expect(isGuid(value)).toBe(true);
	});

	it.each(['', '3f2504e0', `${ACTOR}0`, '3f2504e04f8911d39a0c0305e82c3301', 'not-a-guid'])(
		'rejects %s',
		(value) => {
			expect(isGuid(value)).toBe(false);
		}
	);
});

describe('isCalendarDay', () => {
	it.each(['2026-01-31', '2024-02-29'])('accepts %s', (value) => {
		expect(isCalendarDay(value)).toBe(true);
	});

	it.each([
		'',
		'0000-01-01',
		'2026-02-30',
		'2026-13-01',
		'2026-1-1',
		'2026-01-01T00:00:00Z',
		'yesterday'
	])('rejects %s', (value) => {
		expect(isCalendarDay(value)).toBe(false);
	});
});

describe('parseAuditLogParams', () => {
	it('reads every filter and the page', () => {
		const params = new URLSearchParams({
			actor: ACTOR,
			action: 'AdminSetRolePermissions',
			targetType: 'Role',
			targetId: TARGET,
			from: '2026-01-01',
			to: '2026-01-31',
			page: '3'
		});

		expect(parseAuditLogParams(params)).toEqual({ filters: FULL, page: 3 });
	});

	it('defaults to no filters on the first page', () => {
		expect(parseAuditLogParams(new URLSearchParams())).toEqual({
			filters: EMPTY_AUDIT_LOG_FILTERS,
			page: 1
		});
	});

	it('drops values the API would reject instead of failing the page', () => {
		const params = new URLSearchParams({
			actor: 'bob@example.com',
			action: 'loginsuccess',
			targetType: 'Job',
			targetId: '42',
			from: '2026-02-30',
			to: 'today'
		});

		expect(parseAuditLogParams(params).filters).toEqual(EMPTY_AUDIT_LOG_FILTERS);
	});

	it.each(['0', '-1', '1.5', 'abc', '1e400', '107374184'])(
		'reads page %s as the first page',
		(page) => {
			expect(parseAuditLogParams(new URLSearchParams({ page })).page).toBe(1);
		}
	);

	it('keeps a reversed range so the page can explain it', () => {
		const { filters } = parseAuditLogParams(
			new URLSearchParams({ from: '2026-02-01', to: '2026-01-01' })
		);

		expect(isRangeReversed(filters)).toBe(true);
	});
});

describe('isRangeReversed', () => {
	it.each([
		['2026-01-01', '2026-01-31', false],
		['2026-01-01', '2026-01-01', false],
		['2026-01-02', '2026-01-01', true],
		['', '2026-01-01', false],
		['2026-01-01', '', false]
	])('from %s to %s is reversed: %s', (from, to, expected) => {
		expect(isRangeReversed({ from, to })).toBe(expected);
	});
});

describe('hasAuditLogFilters', () => {
	it('is false without filters and true with any', () => {
		expect(hasAuditLogFilters(EMPTY_AUDIT_LOG_FILTERS)).toBe(false);
		expect(hasAuditLogFilters({ ...EMPTY_AUDIT_LOG_FILTERS, to: '2026-01-01' })).toBe(true);
	});
});

describe('toAuditLogSearch', () => {
	it('round-trips through parseAuditLogParams', () => {
		const search = toAuditLogSearch(FULL, 4);

		expect(parseAuditLogParams(new URLSearchParams(search))).toEqual({ filters: FULL, page: 4 });
	});

	it('leaves out empty filters and the first page', () => {
		expect(toAuditLogSearch({ ...EMPTY_AUDIT_LOG_FILTERS, action: 'Logout' }, 1)).toBe(
			'?action=Logout'
		);
		expect(toAuditLogSearch(EMPTY_AUDIT_LOG_FILTERS)).toBe('');
	});
});

describe('toAuditLogQuery', () => {
	it('maps every filter and spans whole UTC days', () => {
		expect(toAuditLogQuery(FULL, 2)).toEqual({
			actorUserId: ACTOR,
			action: 'AdminSetRolePermissions',
			targetEntityType: 'Role',
			targetEntityId: TARGET,
			from: '2026-01-01T00:00:00.000Z',
			to: '2026-01-31T23:59:59.999999Z',
			pageNumber: 2,
			pageSize: AUDIT_LOG_PAGE_SIZE
		});
	});

	it('sends no filter that is not set', () => {
		expect(toAuditLogQuery(EMPTY_AUDIT_LOG_FILTERS, 1)).toEqual({
			actorUserId: undefined,
			action: undefined,
			targetEntityType: undefined,
			targetEntityId: undefined,
			from: undefined,
			to: undefined,
			pageNumber: 1,
			pageSize: AUDIT_LOG_PAGE_SIZE
		});
	});
});
