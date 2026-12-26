import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import * as m from '#lib/paraglide/messages';
import { MOCK_USER } from '../../../test-utils';
import UserNav from './UserNav.svelte';

describe('UserNav', () => {
	it('names the account menu trigger', () => {
		const { body } = render(UserNav, {
			props: {
				user: {
					...MOCK_USER,
					roles: [],
					permissions: [],
					hasAvatar: false,
					twoFactorEnabled: false,
					linkedProviders: [],
					hasPassword: true
				}
			}
		});

		expect(body).toContain('<span class="sr-only">Account menu</span>');
	});

	it('translates the trigger name', () => {
		expect(m.nav_accountMenu({}, { locale: 'cs' })).toBe('Nabídka účtu');
	});
});
