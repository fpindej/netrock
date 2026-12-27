import { afterEach, describe, expect, it } from 'vitest';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import type { AdminRole } from '#lib/types';
import {
	getRolePositionImpact,
	getRolePositionList,
	getRolePositionSummary
} from './role-position';

/** A custom platform role as the roles list returns it. */
function makeRole(id: string, rank: number, overrides: Partial<AdminRole> = {}): AdminRole {
	return {
		id,
		name: id,
		rank,
		isSystem: false,
		scope: 'Platform',
		userCount: 0,
		permissions: [],
		grantsAllPermissions: false,
		canManage: false,
		canEditDescription: false,
		heldByCaller: false,
		missingPermissions: [],
		...overrides
	};
}

const SUPERUSER = makeRole('Superuser', 9000, { isSystem: true, scope: 'Platform' });
const ADMIN = makeRole('Admin', 4217, { isSystem: true });
const SUPPORT = makeRole('Support', 3109);
const HELPDESK = makeRole('Helpdesk', 3109);
const REVIEWER = makeRole('Reviewer', 2551);
const USER = makeRole('User', 1733, { isSystem: true });
const AUDITOR = makeRole('Auditor', 811);
const DRAFT = makeRole('Draft', 0);

const ROLES = [SUPERUSER, ADMIN, SUPPORT, HELPDESK, REVIEWER, USER, AUDITOR, DRAFT];

const originalGetLocale = getLocale;
afterEach(() => overwriteGetLocale(originalGetLocale));

describe('getRolePositionSummary', () => {
	it('places a role between its neighbouring levels', () => {
		expect(getRolePositionSummary(ROLES, REVIEWER)).toEqual([
			'Below Support and Helpdesk',
			'Above User'
		]);
	});

	it('names the roles it ties with', () => {
		expect(getRolePositionSummary(ROLES, SUPPORT)).toEqual([
			'Same level as Helpdesk',
			'Below Admin',
			'Above Reviewer'
		]);
	});

	it('places the highest custom role below the operator', () => {
		expect(getRolePositionSummary(ROLES, ADMIN)).toEqual([
			'Below Superuser',
			'Above Support and Helpdesk'
		]);
	});

	it('calls the top level the highest when the operator is absent', () => {
		expect(getRolePositionSummary([ADMIN, USER], ADMIN)).toEqual(['Highest level', 'Above User']);
	});

	it('sits the lowest level with authority above No authority', () => {
		expect(getRolePositionSummary(ROLES, AUDITOR)).toEqual(['Below User', 'Above No authority']);
	});

	it('names No authority for a role at rank 0, tied or not', () => {
		expect(getRolePositionSummary(ROLES, DRAFT)).toEqual(['No authority']);
		expect(getRolePositionSummary([...ROLES, makeRole('Other', 0)], DRAFT)).toEqual([
			'No authority'
		]);
	});

	it('names the first role below the operator', () => {
		expect(getRolePositionSummary(ROLES, SUPERUSER)).toEqual(['Highest level', 'Above Admin']);
	});

	it('leaves the role itself out, so its own stale entry never ties with it', () => {
		const moved = { ...REVIEWER, rank: 1000 };
		expect(getRolePositionSummary(ROLES, moved)).toEqual(['Below User', 'Above Auditor']);
	});

	it('names the first three roles of a crowded level and counts the rest', () => {
		const tied = ['A', 'B', 'C', 'D'].map((name) => makeRole(`Twin ${name}`, 2551));
		expect(getRolePositionSummary([...ROLES, ...tied], REVIEWER)[0]).toBe(
			'Same level as Twin A, Twin B, Twin C +1 more'
		);
	});

	it('words the parts in Czech', () => {
		overwriteGetLocale(() => 'cs');
		expect(getRolePositionSummary(ROLES, SUPPORT)).toEqual([
			'Na stejné úrovni jako Helpdesk',
			'Pod Admin',
			'Nad Reviewer'
		]);
	});
});

describe('getRolePositionList', () => {
	/** The names of each listed level, "*" marking the role itself. */
	function names(list: ReturnType<typeof getRolePositionList>): string[][] {
		return list.levels.map((level) => [
			...(level.isOwn ? ['*'] : []),
			...level.roles.map((role) => role.name)
		]);
	}

	it('lists two levels on either side and always closes with No authority', () => {
		const list = getRolePositionList(ROLES, REVIEWER, undefined);
		expect(names(list)).toEqual([
			['Admin'],
			['Support', 'Helpdesk'],
			['*'],
			['User'],
			['Auditor'],
			['Draft']
		]);
		expect(list.levels.at(-1)?.noAuthority).toBe(true);
		expect(list.moreAbove).toBe(true);
		expect(list.moreBelow).toBe(false);
	});

	it('says when levels are left out above or below', () => {
		const top = getRolePositionList(ROLES, ADMIN, undefined);
		expect(names(top)).toEqual([
			['Superuser'],
			['*'],
			['Support', 'Helpdesk'],
			['Reviewer'],
			['Draft']
		]);
		expect(top.moreAbove).toBe(false);
		expect(top.moreBelow).toBe(true);

		const low = getRolePositionList(ROLES, AUDITOR, undefined);
		expect(names(low)).toEqual([['Reviewer'], ['User'], ['*'], ['Draft']]);
		expect(low.moreAbove).toBe(true);
	});

	it('puts a role at rank 0 on the No authority level', () => {
		const list = getRolePositionList(ROLES, DRAFT, undefined);
		expect(names(list)).toEqual([['User'], ['Auditor'], ['*']]);
		expect(list.moreAbove).toBe(true);
	});

	it('shows an empty No authority level', () => {
		const list = getRolePositionList([ADMIN, SUPPORT], SUPPORT, undefined);
		expect(names(list)).toEqual([['Admin'], ['*'], []]);
	});

	it('names the first three roles of a level and counts the rest, still marking the caller', () => {
		const drafts = ['A', 'B', 'C', 'D'].map((name) => makeRole(`Draft ${name}`, 0));
		const held = makeRole('Draft E', 0, { heldByCaller: true });
		const list = getRolePositionList([...ROLES, ...drafts, held], AUDITOR, 0);
		const floor = list.levels.at(-1);
		expect(floor?.roles.map((role) => role.name)).toEqual(['Draft', 'Draft A', 'Draft B']);
		expect(floor?.moreCount).toBe(3);
		expect(floor?.callerUnnamed).toBe(true);
	});

	it('leaves the badge to a named held role when an unnamed one is held too', () => {
		const drafts = ['A', 'B'].map((name) => makeRole(`Draft ${name}`, 0));
		const roles = [
			...ROLES.map((role) => (role.id === 'Draft' ? { ...role, heldByCaller: true } : role)),
			...drafts,
			makeRole('Draft C', 0, { heldByCaller: true })
		];
		const floor = getRolePositionList(roles, AUDITOR, 0).levels.at(-1);
		expect(floor?.roles.map((role) => role.name)).toEqual(['Draft', 'Draft A', 'Draft B']);
		expect(floor?.callerUnnamed).toBe(false);
	});

	it('omits historical roles from position, neighbours and user impact', () => {
		const roles = [...ROLES, makeRole('Legacy', 5000, { scope: 'Tenant' })];
		expect(names(getRolePositionList(roles, SUPERUSER, undefined))).toEqual([
			['*'],
			['Admin'],
			['Support', 'Helpdesk'],
			['Draft']
		]);
		expect(getRolePositionSummary(roles, ADMIN)).toEqual(getRolePositionSummary(ROLES, ADMIN));
		expect(getRolePositionImpact(roles, ADMIN)).toEqual(getRolePositionImpact(ROLES, ADMIN));
	});

	it('marks the caller level from a held role at the pin rank, as the roles page does', () => {
		const roles = ROLES.map((role) =>
			role.id === 'Admin' || role.id === 'User' ? { ...role, heldByCaller: true } : role
		);
		const list = getRolePositionList(roles, REVIEWER, 4217);
		// Admin is named, so it carries the badge itself; no row closes with one.
		expect(list.levels[0]?.roles.map((role) => role.name)).toEqual(['Admin']);
		expect(list.levels.map((level) => level.callerUnnamed)).toEqual([
			false,
			false,
			false,
			false,
			false,
			false
		]);
		expect(list.levels.map((level) => level.ownPinned)).toEqual([
			false,
			false,
			false,
			false,
			false,
			false
		]);
	});

	it('pins the role itself when the caller holds it at the pin rank', () => {
		const held = { ...REVIEWER, heldByCaller: true };
		const list = getRolePositionList(ROLES, held, 2551);
		expect(list.levels.map((level) => level.ownPinned)).toEqual(
			list.levels.map((level) => level.isOwn)
		);
		expect(list.levels.some((level) => level.ownPinned)).toBe(true);
		expect(list.levels.some((level) => level.callerUnnamed)).toBe(false);
	});
});

describe('getRolePositionImpact', () => {
	it('names whom its users outrank and who can manage them', () => {
		expect(getRolePositionImpact(ROLES, REVIEWER)).toEqual({
			outranks:
				'Users whose highest role is Reviewer outrank users whose highest role is User, Auditor, or Draft.',
			managedBy:
				'Users with a role above it, such as Support or Helpdesk, can manage users with Reviewer if they hold the matching permissions.'
		});
	});

	it('counts the outranked roles past three', () => {
		expect(getRolePositionImpact(ROLES, ADMIN).outranks).toBe(
			'Users whose highest role is Admin outrank users whose highest role is Support, Helpdesk, Reviewer +3 more.'
		);
	});

	it('outranks only users without roles when no role is below', () => {
		expect(getRolePositionImpact([ADMIN, SUPPORT], SUPPORT).outranks).toBe(
			'Users whose highest role is Support outrank only users without roles.'
		);
	});

	it('outranks no one on No authority', () => {
		expect(getRolePositionImpact(ROLES, DRAFT).outranks).toBe(
			'Users whose highest role is Draft outrank no one.'
		);
	});

	it('has no managed-by line at the top', () => {
		expect(getRolePositionImpact(ROLES, SUPERUSER).managedBy).toBeUndefined();
	});
});
