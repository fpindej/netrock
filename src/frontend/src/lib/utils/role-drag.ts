/**
 * Roles page drag and drop: where the places of a dragged role show on the ladder. Display only:
 * which places are open comes from each option's `canPlace` and `isCurrent`, and the move itself
 * goes through the same request as the Move dialog. The ladder positions are found by the anchor
 * role in the roles list; an option whose anchor the list does not have shows nowhere, so a place
 * is never guessed.
 */

import type { AdminRole, RolePlacementOption } from '#lib/types';
import { getRoleLadderLevels } from './role-ladder';
import { getPlacementOptionKind } from './role-placement';

/** The pointer query that offers drag and drop: a mouse, which is fine and can hover. */
export const ROLE_DRAG_POINTER_QUERY = '(pointer: fine) and (hover: hover)';

/** A place a dragged role can be dropped on. */
export interface RoleDropTarget {
	/** The option's index in the server's options list, the value a drop reports. */
	index: number;
}

/** The drop targets of a dragged role, by where they show on the ladder. */
export interface RoleDropTargets {
	/**
	 * "New level here" lines, by the index of the platform level they sit above (the number of
	 * platform levels for the line just above No authority).
	 */
	gaps: Map<number, RoleDropTarget>;
	/** "Join this level" highlights, by platform level index. */
	levels: Map<number, RoleDropTarget>;
	/** The No authority level, when the role can be dropped there. */
	noAuthority?: RoleDropTarget;
}

/** No drop targets: the ladder when nothing is dragged, or while the places load. */
export const NO_ROLE_DROP_TARGETS: RoleDropTargets = { gaps: new Map(), levels: new Map() };

/** Whether a place takes a drop: open to the caller and not where the role already is. */
export function isRoleDropPlace(option: RolePlacementOption): boolean {
	return option.canPlace && !option.isCurrent;
}

/**
 * Maps the places of a dragged role to the ladder the roles page renders from `roles`: a gap
 * (`Above`/`Below`) to the line between two platform levels, a level (`SameAs`) to that level and
 * `NoAuthority` to the No authority level. Locked places, the current place, the role's own level
 * and unknown placements get no target. `Above(level k)` and `Below(level k - 1)` name the same
 * gap; the first one in the list wins.
 */
export function getRoleDropTargets(
	options: RolePlacementOption[],
	roles: AdminRole[]
): RoleDropTargets {
	const { platform, noAuthority } = getRoleLadderLevels(roles);
	return mapRoleDropTargets(options, platform, noAuthority);
}

/** Map one catalog's options to its positive levels and base. A lone local role can leave the base. */
export function mapRoleDropTargets(
	options: RolePlacementOption[],
	platform: { id: string }[][],
	noAuthority: { id: string }[],
	loneWorkspaceRole = false
): RoleDropTargets {
	const levelIndexById = new Map<string, number>();
	platform.forEach((level, index) => {
		for (const role of level) levelIndexById.set(role.id, index);
	});
	const noAuthorityIds = new Set(noAuthority.map((role) => role.id));

	const targets: RoleDropTargets = { gaps: new Map(), levels: new Map() };
	options.forEach((option, index) => {
		if (!isRoleDropPlace(option)) return;
		const target = { index };
		const anchorId = option.anchorRoleId ?? undefined;
		const anchorLevel = anchorId === undefined ? undefined : levelIndexById.get(anchorId);

		switch (getPlacementOptionKind(option)) {
			case 'noAuthority':
				targets.noAuthority ??= target;
				return;
			case 'level':
				if (option.placement === 'SameAs' && anchorLevel !== undefined) {
					if (!targets.levels.has(anchorLevel)) targets.levels.set(anchorLevel, target);
				}
				return;
			case 'gap': {
				let gap: number | undefined;
				if (anchorLevel !== undefined) {
					gap = option.placement === 'Above' ? anchorLevel : anchorLevel + 1;
				} else if (
					option.placement === 'Above' &&
					((anchorId !== undefined && noAuthorityIds.has(anchorId)) ||
						(loneWorkspaceRole && anchorId === undefined))
				) {
					// Above a role at rank 0: the line just above No authority. Nothing sits below it.
					gap = platform.length;
				}
				if (gap !== undefined && !targets.gaps.has(gap)) targets.gaps.set(gap, target);
				return;
			}
			default:
				// The role's own level is always its current place.
				return;
		}
	});
	return targets;
}

/** How close, in pixels, to the top or bottom of the scrolled area a drag scrolls it. */
const ROLE_DRAG_SCROLL_EDGE = 48;

/**
 * How far to scroll the page in one frame while a role is dragged at `y`, so a place out of view
 * can be reached without the wheel: negative up, positive down, 0 away from the edges. The step
 * grows from 1 to `maxStep` as the pointer nears or passes the edge of the visible area between
 * `top` and `bottom`; an area too short for two edges never scrolls.
 */
export function getRoleDragScrollStep(
	y: number,
	top: number,
	bottom: number,
	maxStep: number,
	edge: number = ROLE_DRAG_SCROLL_EDGE
): number {
	if (bottom - top < edge * 2) return 0;
	const step = (depth: number) => Math.ceil(maxStep * Math.min(1, depth / edge));
	if (y < top + edge) return -step(top + edge - y);
	if (y > bottom - edge) return step(y - (bottom - edge));
	return 0;
}
