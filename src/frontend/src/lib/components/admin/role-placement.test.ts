import { beforeEach, describe, expect, it, vi } from 'vitest';
import { refreshAll } from '$app/navigation';
import type { RolePlacementOption } from '#lib/types';

const { GET, PUT, toastError } = vi.hoisted(() => ({
	GET: vi.fn(),
	PUT: vi.fn(),
	toastError: vi.fn()
}));

vi.mock('#lib/api/client.ts', () => ({ browserClient: { GET, PUT } }));
vi.mock('#lib/components/ui/sonner', () => ({
	toast: { error: toastError, success: vi.fn() }
}));

const { getPlacementDialogUpdate, loadRolePlacements, submitRolePlacement } =
	await import('./role-placement');

const ROLE_ID = 'role-auditor';
const JOIN_SUPPORT: RolePlacementOption = {
	anchorRoleId: 'role-support',
	anchorRoleName: 'Support',
	placement: 'SameAs',
	canPlace: true,
	lockReason: null,
	isCurrent: false,
	respacedRoleCount: 0
};
const NO_AUTHORITY: RolePlacementOption = {
	anchorRoleId: null,
	anchorRoleName: null,
	placement: 'NoAuthority',
	canPlace: true,
	lockReason: null,
	isCurrent: false,
	respacedRoleCount: 0
};

/** A ProblemDetails failure as the typed client returns it. */
function problem(status: number, code: string, headers: Record<string, string> = {}) {
	return {
		response: new Response(null, { status, headers }),
		error: { status, title: 'Error', detail: 'Server detail', code }
	};
}

const cooldown = { start: vi.fn() };

beforeEach(() => {
	vi.clearAllMocks();
});

describe('loadRolePlacements', () => {
	it('returns the options of the role', async () => {
		GET.mockResolvedValue({
			response: new Response(null, { status: 200 }),
			data: { roleId: ROLE_ID, currentRank: 110, options: [JOIN_SUPPORT] }
		});

		await expect(loadRolePlacements(ROLE_ID)).resolves.toEqual([JOIN_SUPPORT]);
		expect(GET).toHaveBeenCalledWith('/api/v1/admin/roles/{id}/placements', {
			params: { path: { id: ROLE_ID } }
		});
	});

	it('returns null when the places could not be loaded', async () => {
		GET.mockResolvedValue({ response: new Response(null, { status: 404 }), data: undefined });

		await expect(loadRolePlacements(ROLE_ID)).resolves.toBeNull();
	});
});

describe('submitRolePlacement', () => {
	it('sends the anchor and placement of the chosen place and reloads the roles list', async () => {
		PUT.mockResolvedValue({
			response: new Response(null, { status: 200 }),
			data: { rank: 120, respacedRoleIds: [] }
		});

		await expect(submitRolePlacement(ROLE_ID, JOIN_SUPPORT, cooldown)).resolves.toEqual({
			status: 'moved'
		});
		expect(PUT).toHaveBeenCalledWith('/api/v1/admin/roles/{id}/position', {
			params: { path: { id: ROLE_ID } },
			body: { anchorRoleId: 'role-support', placement: 'SameAs' }
		});
		expect(refreshAll).toHaveBeenCalledOnce();
		expect(GET).not.toHaveBeenCalled();
	});

	it('sends no anchor for No authority', async () => {
		PUT.mockResolvedValue({ response: new Response(null, { status: 200 }), data: {} });

		await submitRolePlacement(ROLE_ID, NO_AUTHORITY, cooldown);

		expect(PUT).toHaveBeenCalledWith('/api/v1/admin/roles/{id}/position', {
			params: { path: { id: ROLE_ID } },
			body: { anchorRoleId: null, placement: 'NoAuthority' }
		});
	});

	it('reloads the places and the roles list on a conflict, a 400 told apart by its code', async () => {
		PUT.mockResolvedValue(problem(400, 'roles_position_conflict'));
		GET.mockResolvedValue({
			response: new Response(null, { status: 200 }),
			data: { roleId: ROLE_ID, currentRank: 110, options: [NO_AUTHORITY] }
		});

		await expect(submitRolePlacement(ROLE_ID, JOIN_SUPPORT, cooldown)).resolves.toEqual({
			status: 'stale',
			message: 'Roles changed while you were editing. Choose the place again.',
			options: [NO_AUTHORITY]
		});
		expect(GET).toHaveBeenCalledWith('/api/v1/admin/roles/{id}/placements', {
			params: { path: { id: ROLE_ID } }
		});
		expect(refreshAll).toHaveBeenCalledOnce();
		expect(toastError).not.toHaveBeenCalled();
	});

	it('reports places that could not be reloaded after a conflict', async () => {
		PUT.mockResolvedValue(problem(400, 'roles_position_conflict'));
		GET.mockResolvedValue({ response: new Response(null, { status: 500 }), data: undefined });

		const result = await submitRolePlacement(ROLE_ID, JOIN_SUPPORT, cooldown);

		expect(result).toMatchObject({ status: 'stale', options: null });
	});

	it.each([
		[
			'roles_position_anchor_not_found',
			'A role next to that place no longer exists. Choose the place again.'
		],
		['validation_failed', 'That place can no longer be used. Choose the place again.']
	])('reloads the places on %s', async (code, message) => {
		PUT.mockResolvedValue(problem(400, code));
		GET.mockResolvedValue({ response: new Response(null, { status: 200 }), data: { options: [] } });

		await expect(submitRolePlacement(ROLE_ID, JOIN_SUPPORT, cooldown)).resolves.toEqual({
			status: 'stale',
			message,
			options: []
		});
		expect(GET).toHaveBeenCalledOnce();
		expect(refreshAll).toHaveBeenCalledOnce();
	});

	it('reloads only the roles list when the role no longer exists, as its places would 404 too', async () => {
		PUT.mockResolvedValue(problem(404, 'roles_role_not_found'));

		await expect(submitRolePlacement(ROLE_ID, JOIN_SUPPORT, cooldown)).resolves.toEqual({
			status: 'gone',
			message: 'This role no longer exists.'
		});
		expect(GET).not.toHaveBeenCalled();
		expect(refreshAll).toHaveBeenCalledOnce();
	});

	it.each([
		['roles_position_no_room', 400, 'There is no room at that place. Choose another place.'],
		[
			'roles_rank_insufficient',
			400,
			'You cannot move a role on your level or above, or move a role to your level or above.'
		],
		['roles_rank_out_of_range', 400, 'That place is outside the levels custom roles can use.'],
		[
			'roles_rank_requires_verified_holders',
			400,
			'Every user with this role must verify their email address before the role can move up.'
		],
		[
			'roles_system_role_rank_cannot_be_changed',
			400,
			'System roles keep a fixed level and cannot be moved.'
		]
	])('translates %s without reloading', async (code, status, message) => {
		PUT.mockResolvedValue(problem(status, code));

		await expect(submitRolePlacement(ROLE_ID, JOIN_SUPPORT, cooldown)).resolves.toEqual({
			status: 'failed',
			message
		});
		expect(GET).not.toHaveBeenCalled();
		expect(refreshAll).not.toHaveBeenCalled();
	});

	it('shows a forbidden move inline and keeps the places available', async () => {
		PUT.mockResolvedValue(problem(403, 'roles_target_permissions_unheld'));
		await expect(submitRolePlacement(ROLE_ID, JOIN_SUPPORT, cooldown)).resolves.toEqual({
			status: 'failed',
			message: 'You cannot manage a role that has permissions you do not hold.'
		});
		expect(refreshAll).not.toHaveBeenCalled();
		expect(GET).not.toHaveBeenCalled();
	});

	it('allows retry after a network failure loading or saving places', async () => {
		GET.mockRejectedValueOnce(new TypeError('offline'));
		await expect(loadRolePlacements(ROLE_ID)).resolves.toBeNull();
		PUT.mockRejectedValueOnce(new TypeError('offline'));
		await expect(submitRolePlacement(ROLE_ID, JOIN_SUPPORT, cooldown)).resolves.toEqual({
			status: 'failed',
			message: 'Failed to move the role'
		});
	});

	it('falls back to the server detail for a code it does not know', async () => {
		PUT.mockResolvedValue(problem(400, 'roles_something_new'));

		await expect(submitRolePlacement(ROLE_ID, JOIN_SUPPORT, cooldown)).resolves.toEqual({
			status: 'failed',
			message: 'Server detail'
		});
	});

	it('leaves a rate limit to the shared toast and cooldown', async () => {
		PUT.mockResolvedValue(problem(429, 'rate_limited', { 'Retry-After': '30' }));

		await expect(submitRolePlacement(ROLE_ID, JOIN_SUPPORT, cooldown)).resolves.toEqual({
			status: 'handled'
		});
		expect(cooldown.start).toHaveBeenCalledWith(30);
		expect(toastError).toHaveBeenCalledOnce();
	});
});

describe('getPlacementDialogUpdate', () => {
	it('closes the dialog after a move or when the role is gone', () => {
		expect(getPlacementDialogUpdate({ status: 'moved' }, true)).toEqual({ action: 'close' });
		expect(getPlacementDialogUpdate({ status: 'gone', message: 'Gone' }, true)).toEqual({
			action: 'close'
		});
	});

	it('shows the fresh places with the message after a stale place', () => {
		expect(
			getPlacementDialogUpdate(
				{ status: 'stale', message: 'Choose again', options: [NO_AUTHORITY] },
				true
			)
		).toEqual({ action: 'showPlaces', message: 'Choose again', options: [NO_AUTHORITY] });
	});

	it('keeps the choice and shows the message after a failed move', () => {
		expect(getPlacementDialogUpdate({ status: 'failed', message: 'No room' }, true)).toEqual({
			action: 'showError',
			message: 'No room'
		});
	});

	it('leaves a rate limit to the shared toast', () => {
		expect(getPlacementDialogUpdate({ status: 'handled' }, true)).toEqual({ action: 'none' });
	});

	it.each([
		{ status: 'moved' as const },
		{ status: 'gone' as const, message: 'Gone' },
		{ status: 'stale' as const, message: 'Choose again', options: [NO_AUTHORITY] },
		{ status: 'failed' as const, message: 'No room' }
	])(
		'changes nothing once the dialog was closed or opened again for another role ($status)',
		(result) => {
			expect(getPlacementDialogUpdate(result, false)).toEqual({ action: 'none' });
		}
	);
});

describe('workspace placement', () => {
	const catalog = {
		tenantId: 'workspace-a',
		membershipId: 'admin-a',
		revision: 'displayed',
		signal: new AbortController().signal
	};

	it('keeps the membership and catalog from the displayed workspace for the entire move', async () => {
		GET.mockResolvedValue({
			response: new Response(),
			data: { revision: catalog.revision, options: [JOIN_SUPPORT] }
		});
		PUT.mockResolvedValue({ response: new Response(null, { status: 204 }) });
		await expect(loadRolePlacements(ROLE_ID, catalog)).resolves.toEqual([JOIN_SUPPORT]);
		const params = { path: { tenantId: catalog.tenantId, roleId: ROLE_ID } };
		expect(GET).toHaveBeenCalledWith('/api/v1/t/{tenantId}/roles/{roleId}/placements', {
			params,
			signal: catalog.signal
		});
		await expect(submitRolePlacement(ROLE_ID, JOIN_SUPPORT, cooldown, catalog)).resolves.toEqual({
			status: 'moved'
		});
		expect(PUT).toHaveBeenCalledWith('/api/v1/t/{tenantId}/roles/{roleId}/position', {
			params,
			signal: catalog.signal,
			body: {
				expectedMembershipId: catalog.membershipId,
				expectedRevision: catalog.revision,
				anchorRoleId: JOIN_SUPPORT.anchorRoleId,
				placement: 'SameAs'
			}
		});
		expect(refreshAll).toHaveBeenCalledOnce();
	});

	it('discards places from a changed catalog before the user can choose', async () => {
		GET.mockResolvedValue({
			response: new Response(),
			data: { revision: 'changed', options: [JOIN_SUPPORT] }
		});
		await expect(loadRolePlacements(ROLE_ID, catalog)).resolves.toBeNull();
		expect(refreshAll).toHaveBeenCalledOnce();
		expect(PUT).not.toHaveBeenCalled();
	});

	it('closes on a stale workspace without fetching any platform roles', async () => {
		PUT.mockResolvedValue(problem(409, 'workspace_role_changed'));
		await expect(
			submitRolePlacement(ROLE_ID, JOIN_SUPPORT, cooldown, catalog)
		).resolves.toMatchObject({ status: 'gone' });
		expect(refreshAll).toHaveBeenCalledOnce();
		expect(GET).not.toHaveBeenCalled();
	});
});
