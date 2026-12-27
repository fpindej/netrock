import { describe, it, expect, vi } from 'vitest';
import { render } from 'svelte/server';
import { MOCK_USER } from '../../../test-utils';
import { getDayPart } from './home-time';
import * as dashboard from '#lib/components/dashboard';
import { createDashboardResources, type DashboardResources } from './resources';
import type { AdminUserPage } from '#lib/types';
import Home from '../../../routes/(app)/dashboard/+page.svelte';

function home(permissions: string[], overrides?: Partial<DashboardResources>) {
	const user = {
		...MOCK_USER,
		roles: [],
		permissions,
		hasAvatar: false,
		twoFactorEnabled: false,
		linkedProviders: [],
		hasPassword: true
	};
	if (overrides) {
		vi.spyOn(dashboard, 'createDashboardResources').mockReturnValueOnce({
			...createDashboardResources(user),
			...overrides
		});
	}
	return render(Home, {
		props: {
			data: {
				user,
				sidebarOpen: true,
				ownerOffers: [],
				invitations: [],
				destinations: [],
				assistantAvailable: false,
				backendError: null,
				hadSession: true,
				locale: 'en',
				apiUrl: undefined
			}
		}
	}).body;
}
const emptyPage: AdminUserPage = {
	items: [],
	totalCount: 0,
	pageNumber: 1,
	pageSize: 1,
	totalPages: 0,
	hasNextPage: false,
	hasPreviousPage: false
};
const ready = <T>(data: T) => ({ status: 'ready' as const, data, ensure: vi.fn(), load: vi.fn() });
const unavailable = { ...ready(null), status: 'unavailable' as const };

describe('Home', () => {
	it('drops an unavailable session figure', () => {
		expect(home([], { sessions: unavailable })).not.toContain('Sessions');
	});
	it('shows dated, masked rows only and keeps zero invitations distinct from unavailable', () => {
		const masked = {
			...MOCK_USER,
			id: 'recent',
			roles: [],
			username: 'm***@e***.com',
			email: 'm***@e***.com',
			createdAt: '2026-01-01T00:00:00Z',
			hasAvatar: false,
			lockoutEnabled: true,
			accessFailedCount: 0,
			isLockedOut: false,
			requiresOperatorRecovery: false,
			twoFactorEnabled: false
		};
		const users = ready({
			...emptyPage,
			totalCount: 23,
			items: [masked, { ...masked, id: 'historic', createdAt: null }]
		});
		const html = home(['platform.users.view'], { users, invitations: ready(emptyPage) });
		expect(html).toContain('0 pending invitations');
		expect(html).toContain('settings#security');
		expect(html).toContain('23');
		expect(html).toContain('m***@e***.com');
		expect(html).toContain('admin/users/recent');
		expect(html).not.toContain('admin/users/historic');
		expect(html).not.toContain('Invite a user');
		const partial = home(['platform.users.view'], { users, invitations: unavailable });
		expect(partial).not.toContain('Invitations');
		expect(partial).not.toContain('pending invitations');
		expect(partial).toContain('admin/users/recent');
	});
	it('requires platform.users.view for the list and platform.users.manage for inviting', () => {
		const roles = home(['platform.roles.view', 'platform.users.manage']);
		expect(roles).not.toContain('Recent users');
		expect(roles).not.toContain('Invitations');
		expect(roles).toContain('Your activity');
		const html = home(['platform.users.view', 'platform.users.manage'], {
			users: ready(emptyPage)
		});
		expect(html).toContain('Invite a user');
		expect(html).toContain('No users with a known creation date');
	});
	it('keeps the invitation count when the users request is unavailable', () => {
		const html = home(['platform.users.view'], {
			users: unavailable,
			invitations: ready({ ...emptyPage, totalCount: 1 })
		});
		expect(html).toContain('1 pending invitation');
		expect(html).toContain('admin/users?pending=true');
		expect(html).not.toContain('Recent users');
		expect(html).toContain('Your activity');
	});
	it('shows personal actions without management links to members', () => {
		const html = home([]);
		expect(html).toContain('Your activity');
		expect(html).toContain('#activity');
		expect(html).not.toContain('admin/');
	});
	it('keeps administration separate from platform access', () => {
		const html = home(['platform.users.view', 'platform.roles.view']);
		expect(html).toContain('Find a user');
		expect(html).toContain('Review roles');
		expect(html).not.toContain('Open audit log');
		expect(html).not.toContain('Recent activity');
	});
	it('uses the highest permitted view without exposing other platform actions', () => {
		const html = home(['platform.users.view', 'jobs.view']);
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
