import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import type { UserRoleAssignment } from '#lib/types/index.ts';
import { MOCK_USER } from '../../../../../test-utils';
import Page from './+page.svelte';

// The audit trail card follows the server's canViewAuditTrail; without the role assignment
// the fetch is attempted, so the server's 403 decides (it never runs during SSR).

const RESTRICTED = 'You cannot view the audit trail of a user at or above your level.';

/** Renders the user detail page with the given role assignment. */
function renderPage(assignment: UserRoleAssignment | null): string {
	const data = {
		user: { ...MOCK_USER, roles: [...MOCK_USER.roles], permissions: ['users.view'] },
		adminUser: { id: 'target', username: 'target@example.com', roles: ['User'] },
		assignment
	};
	return render(Page, { props: { data } as never }).body;
}

/** A caller who does not outrank the user, so the server denies the audit trail. */
const SAME_RANK: UserRoleAssignment = {
	relation: 'SameRank',
	callerRank: 100,
	targetRank: 100,
	callerHighestRoles: [{ id: 'id-User', name: 'User' }],
	targetHighestRoles: [{ id: 'id-User', name: 'User' }],
	canManage: false,
	canAssignRoles: false,
	canManageTwoFactor: false,
	canViewAuditTrail: false,
	currentRoles: [],
	assignableRoles: []
};

describe('admin user detail page', () => {
	it('restricts the audit trail when the server denies it', () => {
		expect(renderPage(SAME_RANK)).toContain(RESTRICTED);
	});

	it('loads the audit trail when the server allows it', () => {
		expect(renderPage({ ...SAME_RANK, canViewAuditTrail: true })).not.toContain(RESTRICTED);
	});

	it('leaves the audit trail to the server when the role assignment did not load', () => {
		const body = renderPage(null);

		expect(body).not.toContain(RESTRICTED);
		expect(body).toContain('Could not load what you can do with this user.');
	});
});
