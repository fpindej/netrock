import { refreshAll } from '$app/navigation';
import { browserClient, getErrorCode, getErrorMessage, handleMutationError } from '#lib/api';
import type { RolePlacementOption } from '#lib/types';
import { cn } from '#lib/utils';
import * as m from '#lib/paraglide/messages';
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

/** Bound when the workspace ladder mounts. Replaced on a workspace, membership or catalog change. */
export interface WorkspacePlacement {
	tenantId: string;
	membershipId: string;
	revision: string;
	signal: AbortSignal;
}

/** Loads the places a role can move to, or `null` when they could not be loaded. */
export async function loadRolePlacements(
	roleId: string,
	workspace?: WorkspacePlacement
): Promise<RolePlacementOption[] | null> {
	if (workspace) {
		const result = await browserClient
			.GET('/api/v1/t/{tenantId}/roles/{roleId}/placements', {
				params: { path: { tenantId: workspace.tenantId, roleId } },
				signal: workspace.signal
			})
			.catch(() => null);
		if (workspace.signal.aborted) return null;
		if (result?.data && result.data.revision !== workspace.revision) {
			await refreshAll();
			return null;
		}
		return result?.data?.options ?? null;
	}
	const result = await browserClient
		.GET('/api/v1/admin/roles/{id}/placements', {
			params: { path: { id: roleId } }
		})
		.catch(() => null);
	return result?.response.ok ? (result.data?.options ?? null) : null;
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
	cooldown: { start(seconds: number): void },
	workspace?: WorkspacePlacement
): Promise<RolePlacementResult> {
	const result = workspace
		? await browserClient
				.PUT('/api/v1/t/{tenantId}/roles/{roleId}/position', {
					params: { path: { tenantId: workspace.tenantId, roleId } },
					body: {
						expectedMembershipId: workspace.membershipId,
						expectedRevision: workspace.revision,
						anchorRoleId: option.anchorRoleId ?? null,
						placement: option.placement
					},
					signal: workspace.signal
				})
				.catch(() => null)
		: await browserClient
				.PUT('/api/v1/admin/roles/{id}/position', {
					params: { path: { id: roleId } },
					body: {
						anchorRoleId: option.placement === 'NoAuthority' ? null : (option.anchorRoleId ?? null),
						placement: option.placement
					}
				})
				.catch(() => null);
	if (workspace?.signal.aborted) return { status: 'handled' };
	if (!result) return { status: 'failed', message: m.admin_roles_moveError() };
	const { response, error } = result;
	if (response.ok) {
		await refreshAll();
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
	if (workspace && [403, 404, 409].includes(response.status) && code !== 'workspace_change_busy') {
		await refreshAll();
		return { status: 'gone', message };
	}
	if (workspace) return { status: 'failed', message };
	if (code === ROLE_GONE_CODE || (response.status === 404 && !code)) {
		await refreshAll();
		return { status: 'gone', message };
	}
	if (![409, 412].includes(response.status) && (code === null || !STALE_PLACEMENT_CODES.has(code)))
		return { status: 'failed', message };
	const [options] = await Promise.all([loadRolePlacements(roleId), refreshAll()]);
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

/** The class lists of the Move dialog's layout (see `getPlacementDialogLayout`). */
export interface PlacementDialogLayout {
	/** The dialog content: capped at the viewport height, tighter on a short landscape screen. */
	content: string;
	/** The description under the title. */
	description: string;
	/** The form holding the error, the places or their state, and the buttons. */
	form: string;
	/** The error alert. */
	alert: string;
	/** The button row. */
	footer: string;
}

/**
 * The Move dialog's layout for its state. The header and buttons stay while the places and the
 * preview scroll on their own, and the dialog body scrolls only as a last resort. On a short
 * landscape screen (a phone on its side) the padding and gaps shrink, and with the places shown
 * the form is a two-column grid that the picker's list and preview join (`RolePlacementPicker`):
 * the error across the top, the places over the buttons on the left and the preview in its own
 * full-height column on the right, so the button row never squeezes it. An error there moves the
 * description to screen readers (it stays the dialog's accessible description), or the places
 * would drop below their minimum height. A loading, failed or empty state keeps the column.
 */
export function getPlacementDialogLayout(state: {
	error: boolean;
	picker: boolean;
}): PlacementDialogLayout {
	const grid = state.picker;
	return {
		content:
			'flex max-h-[calc(100dvh-2rem)] flex-col overflow-y-auto sm:max-w-3xl landscape-short:max-h-[calc(100dvh-1rem)] landscape-short:gap-3 landscape-short:p-4',
		description: cn(state.error && 'landscape-short:sr-only'),
		form: cn(
			'flex min-h-0 flex-1 flex-col gap-4 landscape-short:gap-3',
			grid && 'landscape-short:grid landscape-short:grid-cols-[minmax(0,1fr)_minmax(0,1fr)]',
			grid &&
				(state.error
					? 'landscape-short:grid-rows-[auto_minmax(0,1fr)_auto]'
					: 'landscape-short:grid-rows-[minmax(0,1fr)_auto]')
		),
		alert: cn(
			'shrink-0 landscape-short:py-2 landscape-short:[&>svg]:top-3',
			grid && 'landscape-short:col-span-2'
		),
		footer: cn(
			'shrink-0 flex-col-reverse sm:flex-row landscape-short:flex-row landscape-short:justify-end',
			grid && 'landscape-short:col-start-1'
		)
	};
}
