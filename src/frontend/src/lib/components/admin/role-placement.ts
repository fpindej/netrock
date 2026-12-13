import { invalidateAll } from '$app/navigation';
import { browserClient, getErrorCode, getErrorMessage, handleMutationError } from '$lib/api';
import type { RolePlacementOption } from '$lib/types';
import * as m from '$lib/paraglide/messages';
import { rolePlacementErrorMessages } from './role-errors';

/**
 * Error codes after which the places on screen are out of date: the roles changed meanwhile, the
 * anchor is gone, or the server no longer accepts the place. The dialog then loads the places and
 * the roles list again before another move.
 */
const STALE_PLACEMENT_CODES = new Set([
	'roles_position_conflict',
	'roles_position_anchor_not_found',
	'validation_failed'
]);

/** The error code of a role that no longer exists; its places would only fail to load too. */
const ROLE_GONE_CODE = 'roles_role_not_found';

/** Loads the places a role can move to, or `null` when they could not be loaded. */
export async function loadRolePlacements(roleId: string): Promise<RolePlacementOption[] | null> {
	const { response, data } = await browserClient.GET('/api/v1/admin/roles/{id}/placements', {
		params: { path: { id: roleId } }
	});
	return response.ok ? (data?.options ?? []) : null;
}

/** The outcome of a move. */
export type RolePlacementResult =
	/** The role is at the place (or already was) and the page data is reloaded. */
	| { status: 'moved' }
	/**
	 * The move failed because the places were out of date; the page data is reloaded and
	 * `options` are the fresh places (`null` when they could not be loaded).
	 */
	| { status: 'stale'; message: string; options: RolePlacementOption[] | null }
	/** The move failed; the message says why. */
	| { status: 'failed'; message: string }
	/**
	 * The role no longer exists. The page data is reloaded: the roles list drops the role, and role
	 * detail shows its not-found page.
	 */
	| { status: 'gone'; message: string }
	/** A rate limit or an unavailable backend, already shown by `handleMutationError`. */
	| { status: 'handled' };

/**
 * Moves a role to one of its places through `PUT /api/v1/admin/roles/{id}/position`. Branches on
 * the error code, not the status: `roles_position_conflict` is a retryable 400. After a move the
 * page data is reloaded; after a stale place the places are loaded again with it, so the next
 * choice is made on what the server has now. A role that no longer exists only reloads the page
 * data (the roles list drops it; role detail shows its not-found page).
 */
export async function submitRolePlacement(
	roleId: string,
	option: RolePlacementOption,
	cooldown: { start(seconds: number): void }
): Promise<RolePlacementResult> {
	const { response, error } = await browserClient.PUT('/api/v1/admin/roles/{id}/position', {
		params: { path: { id: roleId } },
		body: {
			anchorRoleId: option.placement === 'NoAuthority' ? null : (option.anchorRoleId ?? null),
			placement: option.placement ?? 'NoAuthority'
		}
	});
	if (response.ok) {
		await invalidateAll();
		return { status: 'moved' };
	}

	let message: string | undefined;
	handleMutationError(response, error, {
		cooldown,
		fallback: m.admin_roles_moveError(),
		onError() {
			message = getErrorMessage(error, m.admin_roles_moveError(), rolePlacementErrorMessages);
		}
	});
	if (message === undefined) return { status: 'handled' };
	const code = getErrorCode(error);
	if (code === ROLE_GONE_CODE) {
		await invalidateAll();
		return { status: 'gone', message };
	}
	if (code === null || !STALE_PLACEMENT_CODES.has(code)) return { status: 'failed', message };
	const [options] = await Promise.all([loadRolePlacements(roleId), invalidateAll()]);
	return { status: 'stale', message, options };
}

/** What the Move dialog does with the outcome of a move. */
export type RolePlacementDialogUpdate =
	/** The dialog closes. */
	| { action: 'close' }
	/** The dialog shows the message and keeps the choice. */
	| { action: 'showError'; message: string }
	/** The dialog shows the message and the fresh places (`null`: failed to load), and clears the choice. */
	| { action: 'showPlaces'; message: string; options: RolePlacementOption[] | null }
	/** The dialog stays as it is. */
	| { action: 'none' };

/**
 * Maps the outcome of a move to the Move dialog. `stillShown` is false when the dialog was closed,
 * or opened again (for any role), while the move was saving: the outcome then belongs to a dialog
 * that is gone, so it changes nothing on screen, and its places never reach another role's list.
 */
export function getPlacementDialogUpdate(
	result: RolePlacementResult,
	stillShown: boolean
): RolePlacementDialogUpdate {
	if (!stillShown) return { action: 'none' };
	switch (result.status) {
		case 'moved':
		case 'gone':
			return { action: 'close' };
		case 'stale':
			return { action: 'showPlaces', message: result.message, options: result.options };
		case 'failed':
			return { action: 'showError', message: result.message };
		case 'handled':
			return { action: 'none' };
	}
}
