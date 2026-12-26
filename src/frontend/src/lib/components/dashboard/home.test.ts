import { describe, it, expect } from 'vitest';
import { render } from 'svelte/server';
import { MOCK_USER } from '../../../test-utils';
import { getDayPart } from './home-time';
import Home from '../../../routes/(app)/dashboard/+page.svelte';

function home(permissions: string[]) {
	const user = {
		...MOCK_USER,
		roles: [],
		permissions,
		hasAvatar: false,
		twoFactorEnabled: false,
		linkedProviders: [],
		hasPassword: true
	};
	return render(Home, {
		props: {
			data: {
				user,
				sidebarOpen: true,
				backendError: null,
				hadSession: true,
				locale: 'en',
				apiUrl: undefined
			}
		}
	}).body;
}
describe('Home', () => {
	it('shows personal actions without management links to members', () => {
		const html = home([]);
		expect(html).toContain('Your activity');
		expect(html).toContain('#activity');
		expect(html).not.toContain('admin/');
	});
	it('keeps administration separate from platform access', () => {
		const html = home(['users.view', 'roles.view']);
		expect(html).toContain('Find a user');
		expect(html).toContain('Review roles');
		expect(html).not.toContain('Open audit log');
		expect(html).not.toContain('Recent activity');
	});
	it('uses the highest permitted view without exposing other platform actions', () => {
		const html = home(['users.view', 'jobs.view']);
		expect(html).toContain('Review jobs');
		expect(html).toContain('Failing jobs');
		expect(html).not.toContain('Manage providers');
		expect(html).not.toContain('Find a user');
		expect(html).toContain('Your activity');
	});
	it('shows shared events only with audit access', () => {
		expect(home(['audit.view'])).toContain('Recent activity');
		expect(home(['audit.view'])).not.toContain('Failing jobs');
	});
	it('uses local time for the greeting', () => {
		expect([4, 5, 11, 12, 17, 18].map((hour) => getDayPart(new Date(2026, 1, 1, hour)))).toEqual([
			'evening',
			'morning',
			'morning',
			'afternoon',
			'afternoon',
			'evening'
		]);
	});
});
