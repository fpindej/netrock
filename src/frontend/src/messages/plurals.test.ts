import { describe, expect, it } from 'vitest';
import * as m from '#lib/paraglide/messages';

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
	it('uses one and other in English', () => {
		expect(m.admin_roles_manageCount({ count: 1 }, { locale: 'en' })).toBe(
			'You can change 1 role below your level.'
		);
		expect(m.admin_roles_manageCount({ count: 5 }, { locale: 'en' })).toBe(
			'You can change 5 roles below your level.'
		);
	});

	it('uses one, few, many and other in Czech', () => {
		expect(m.admin_roles_manageCount({ count: 1 }, { locale: 'cs' })).toBe(
			'Můžete měnit 1 roli pod vaší úrovní.'
		);
		expect(m.admin_roles_manageCount({ count: 3 }, { locale: 'cs' })).toBe(
			'Můžete měnit 3 role pod vaší úrovní.'
		);
		expect(m.admin_roles_manageCount({ count: 5 }, { locale: 'cs' })).toBe(
			'Můžete měnit 5 rolí pod vaší úrovní.'
		);
		expect(m.admin_roles_manageCount({ count: 1.5 }, { locale: 'cs' })).toBe(
			'Můžete měnit 1.5 role pod vaší úrovní.'
		);
	});
});

describe('admin_roles_placementRespacing plural forms', () => {
	it('uses one and other in English', () => {
		expect(m.admin_roles_placementRespacing({ count: 1 }, { locale: 'en' })).toBe(
			'1 other role shifts to make room; the order of roles does not change.'
		);
		expect(m.admin_roles_placementRespacing({ count: 3 }, { locale: 'en' })).toBe(
			'3 other roles shift to make room; the order of roles does not change.'
		);
	});

	it('uses one, few, many and other in Czech', () => {
		expect(m.admin_roles_placementRespacing({ count: 1 }, { locale: 'cs' })).toBe(
			'1 další role se posune, aby vzniklo místo; pořadí rolí se nemění.'
		);
		expect(m.admin_roles_placementRespacing({ count: 4 }, { locale: 'cs' })).toBe(
			'4 další role se posunou, aby vzniklo místo; pořadí rolí se nemění.'
		);
		expect(m.admin_roles_placementRespacing({ count: 7 }, { locale: 'cs' })).toBe(
			'7 dalších rolí se posune, aby vzniklo místo; pořadí rolí se nemění.'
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

describe('admin_oauthProviders_disableDescription plural forms', () => {
	const text = (count: number, locale: 'en' | 'cs') =>
		m.admin_oauthProviders_disableDescription({ count, provider: 'Google' }, { locale });

	it('uses one and other in English', () => {
		expect(text(1, 'en')).toContain('1 user can sign in only through Google.');
		expect(text(2, 'en')).toContain('2 users can sign in only through Google.');
	});

	it('uses one, few, many and other in Czech', () => {
		expect(text(1, 'cs')).toContain('1 uživatel se může přihlásit pouze přes Google.');
		expect(text(3, 'cs')).toContain('3 uživatelé se mohou přihlásit pouze přes Google.');
		expect(text(5, 'cs')).toContain('5 uživatelů se může přihlásit pouze přes Google.');
		expect(text(1.5, 'cs')).toContain('1.5 uživatele se může přihlásit pouze přes Google.');
	});
});
