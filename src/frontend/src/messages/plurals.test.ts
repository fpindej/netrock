import { describe, expect, it } from 'vitest';
import * as m from '$lib/paraglide/messages';

describe('admin_roles_userCountLabel plural forms', () => {
	it('uses one and other in English', () => {
		expect(m.admin_roles_userCountLabel({ count: 0 }, { locale: 'en' })).toBe('0 users');
		expect(m.admin_roles_userCountLabel({ count: 1 }, { locale: 'en' })).toBe('1 user');
		expect(m.admin_roles_userCountLabel({ count: 2 }, { locale: 'en' })).toBe('2 users');
	});

	it('uses one, few, many and other in Czech', () => {
		expect(m.admin_roles_userCountLabel({ count: 0 }, { locale: 'cs' })).toBe('0 uživatelů');
		expect(m.admin_roles_userCountLabel({ count: 1 }, { locale: 'cs' })).toBe('1 uživatel');
		expect(m.admin_roles_userCountLabel({ count: 2 }, { locale: 'cs' })).toBe('2 uživatelé');
		expect(m.admin_roles_userCountLabel({ count: 4 }, { locale: 'cs' })).toBe('4 uživatelé');
		expect(m.admin_roles_userCountLabel({ count: 5 }, { locale: 'cs' })).toBe('5 uživatelů');
		expect(m.admin_roles_userCountLabel({ count: 1.5 }, { locale: 'cs' })).toBe('1.5 uživatele');
	});
});

describe('admin_users_totalUsers plural forms', () => {
	it('uses one and other in English', () => {
		expect(m.admin_users_totalUsers({ count: 1 }, { locale: 'en' })).toBe('1 user total');
		expect(m.admin_users_totalUsers({ count: 3 }, { locale: 'en' })).toBe('3 users total');
	});

	it('uses one, few, many and other in Czech', () => {
		expect(m.admin_users_totalUsers({ count: 1 }, { locale: 'cs' })).toBe('1 uživatel celkem');
		expect(m.admin_users_totalUsers({ count: 3 }, { locale: 'cs' })).toBe('3 uživatelé celkem');
		expect(m.admin_users_totalUsers({ count: 12 }, { locale: 'cs' })).toBe('12 uživatelů celkem');
		expect(m.admin_users_totalUsers({ count: 0.5 }, { locale: 'cs' })).toBe('0.5 uživatele celkem');
	});
});

describe('admin_roles_manageCount plural forms', () => {
	it('picks the noun by the total in English', () => {
		expect(m.admin_roles_manageCount({ count: 0, total: 1 }, { locale: 'en' })).toBe(
			'You can manage 0 of the 1 role below.'
		);
		expect(m.admin_roles_manageCount({ count: 2, total: 5 }, { locale: 'en' })).toBe(
			'You can manage 2 of the 5 roles below.'
		);
	});

	it('picks the noun by the total in Czech', () => {
		expect(m.admin_roles_manageCount({ count: 0, total: 0 }, { locale: 'cs' })).toBe(
			'Můžete spravovat 0 z 0 rolí níže.'
		);
		expect(m.admin_roles_manageCount({ count: 1, total: 1 }, { locale: 'cs' })).toBe(
			'Můžete spravovat 1 z 1 role níže.'
		);
		expect(m.admin_roles_manageCount({ count: 1, total: 2 }, { locale: 'cs' })).toBe(
			'Můžete spravovat 1 z 2 rolí níže.'
		);
		expect(m.admin_roles_manageCount({ count: 2, total: 5 }, { locale: 'cs' })).toBe(
			'Můžete spravovat 2 z 5 rolí níže.'
		);
	});
});

describe('admin_roles_moreCount plural forms', () => {
	it('uses one and other in English', () => {
		expect(m.admin_roles_moreCount({ count: 1 }, { locale: 'en' })).toBe('+1 more');
		expect(m.admin_roles_moreCount({ count: 3 }, { locale: 'en' })).toBe('+3 more');
	});

	it('uses one, few and other in Czech', () => {
		expect(m.admin_roles_moreCount({ count: 1 }, { locale: 'cs' })).toBe('a 1 další');
		expect(m.admin_roles_moreCount({ count: 3 }, { locale: 'cs' })).toBe('a 3 další');
		expect(m.admin_roles_moreCount({ count: 5 }, { locale: 'cs' })).toBe('a 5 dalších');
	});
});
