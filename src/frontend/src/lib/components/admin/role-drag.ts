import { toast } from '$lib/components/ui/sonner';
import type { AdminRole, RolePlacementOption } from '$lib/types';
import { isRoleDropPlace, type RoleDropTargets } from '$lib/utils';
import * as m from '$lib/paraglide/messages';
import {
	loadRolePlacements,
	submitRolePlacement,
	type RolePlacementResult
} from './role-placement';

/** The role being dragged: what the ladder and the messages need of it. */
export type DraggedRole = Pick<AdminRole, 'id' | 'name'> & { id: string };

/** Where a drag on the roles page is. */
export type RoleDragState =
	/** Nothing is dragged. */
	| { phase: 'idle' }
	/** A role is dragged and its places are loading; a drop now only cancels. */
	| { phase: 'loading'; role: DraggedRole }
	/** A role is dragged over its places. */
	| { phase: 'ready'; role: DraggedRole; options: RolePlacementOption[] }
	/** A role was dropped on a place and the move is saving. */
	| { phase: 'saving'; role: DraggedRole };

/** The state when nothing is dragged. */
export const IDLE_ROLE_DRAG: RoleDragState = { phase: 'idle' };

/** What a drag shows on screen besides its state. */
export interface RoleDragFeedback {
	/** Called on every state change. */
	onChange(state: RoleDragState): void;
	/** Tells screen readers what happened (the ladder's live region). */
	announce(message: string): void;
	/** The rate-limit cooldown the moves share; no drag starts while it runs. */
	cooldown: { readonly active: boolean; start(seconds: number): void };
}

/** What the roles page shows for the outcome of a dropped move. */
export interface RoleDropFeedback {
	/** The toast, if any: a rate limit or an unavailable backend has shown its own already. */
	toast?: { kind: 'success' | 'error'; message: string };
	/** The live region text. */
	announcement: string;
}

/**
 * Maps the outcome of a dropped move to the roles page, as the Move dialog words it. The dialog
 * shows a stale place or a failure inline; a drop has no dialog, so it says so in a toast. Every
 * outcome that changes the roles (moved, stale, gone) has already reloaded the page data.
 */
export function getRoleDropFeedback(result: RolePlacementResult, role: string): RoleDropFeedback {
	switch (result.status) {
		case 'moved': {
			const message = m.admin_roles_moveSuccess({ role });
			return { toast: { kind: 'success', message }, announcement: message };
		}
		case 'stale':
		case 'gone':
		case 'failed':
			return { toast: { kind: 'error', message: result.message }, announcement: result.message };
		case 'handled':
			return { announcement: m.admin_roles_moveError() };
	}
}

/**
 * Drives a drag on the roles page: loads the dragged role's places, then either moves it to the
 * place it is dropped on, through `submitRolePlacement` like the Move dialog, or cancels. Only one
 * drag runs at a time; the outcome of a load for a cancelled drag is dropped. Drag and drop is a
 * pointer-only shortcut: keyboard and touch users move a role with the Move dialog.
 */
export function createRoleDrag(feedback: RoleDragFeedback) {
	let state: RoleDragState = IDLE_ROLE_DRAG;
	/** Bumped by every drag and cancel, so a slow load for an earlier drag is dropped. */
	let token = 0;

	function set(next: RoleDragState) {
		state = next;
		feedback.onChange(next);
	}

	/** Ends a drag that is loading or over its places; a saving move cannot be cancelled. */
	function cancel(): void {
		if (state.phase !== 'loading' && state.phase !== 'ready') return;
		const name = state.role.name ?? '';
		token++;
		set(IDLE_ROLE_DRAG);
		feedback.announce(m.admin_roles_dragCancelled({ role: name }));
	}

	/** Whether a drag can start: nothing is dragged or saving and no cooldown runs. */
	function available(): boolean {
		return state.phase === 'idle' && !feedback.cooldown.active;
	}

	return {
		/** The current state. */
		get state(): RoleDragState {
			return state;
		},

		/** Whether a drag can start: nothing is dragged or saving and no cooldown runs. */
		get available(): boolean {
			return available();
		},

		/**
		 * Starts dragging a role and loads its places. Returns false, changing nothing, while
		 * another drag runs or the rate-limit cooldown is active.
		 */
		async start(role: DraggedRole): Promise<boolean> {
			if (!available()) return false;
			const current = ++token;
			set({ phase: 'loading', role });
			feedback.announce(m.admin_roles_dragStarted({ role: role.name ?? '' }));
			const options = await loadRolePlacements(role.id);
			if (current !== token) return true;
			if (options === null) {
				token++;
				set(IDLE_ROLE_DRAG);
				toast.error(m.admin_roles_moveLoadError());
				feedback.announce(m.admin_roles_moveLoadError());
				return true;
			}
			set({ phase: 'ready', role, options });
			return true;
		},

		cancel,

		/**
		 * Drops the role on the option at `index` (`null`: outside every place). A drop before the
		 * places loaded, outside them or on a place that takes no drop cancels the drag; a drop on
		 * an open place moves the role and reports the outcome.
		 */
		async drop(index: number | null): Promise<void> {
			if (state.phase !== 'ready') {
				cancel();
				return;
			}
			const option = index === null ? undefined : state.options[index];
			if (!option || !isRoleDropPlace(option)) {
				cancel();
				return;
			}
			const role = state.role;
			token++;
			set({ phase: 'saving', role });
			const result = await submitRolePlacement(role.id, option, feedback.cooldown);
			const outcome = getRoleDropFeedback(result, role.name ?? '');
			if (outcome.toast?.kind === 'success') toast.success(outcome.toast.message);
			if (outcome.toast?.kind === 'error') toast.error(outcome.toast.message);
			feedback.announce(outcome.announcement);
			set(IDLE_ROLE_DRAG);
		}
	};
}

/** How far, in pixels, the pointer moves before a press on a handle becomes a drag. */
const ROLE_DRAG_THRESHOLD = 4;

/**
 * How far, in pixels, the pointer moves after the places appeared, or after a highlighted place
 * moved away from under it, before the place under it is highlighted and takes a drop. A drag that
 * is already this far from its press when the places appear counts as moved. A nudge on a handle
 * that ends while the places load never reaches it, so it never drops anywhere.
 */
const ROLE_DRAG_ARM_DISTANCE = 8;

/** What the pointer layer needs of a pointer event, so it runs without a DOM. */
export interface RoleDragPointerEvent {
	pointerId: number;
	/** `mouse`, `pen` or `touch`; only a mouse starts a drag. */
	pointerType?: string;
	/** The button that changed (0: the main button), on a press. */
	button?: number;
	/** The buttons held down, on a move. */
	buttons?: number;
	x: number;
	y: number;
}

/** Where the pointer is during a drag, for the floating card and the highlighted place. */
export interface RoleDragPointerView {
	/** The pointer once a press became a drag, else null. */
	pointer: { x: number; y: number } | null;
	/** The option index of the highlighted place, if any: the only place a release drops on. */
	hovered: number | null;
}

/** What the pointer layer needs of the roles page. */
export interface RoleDragPointerOptions {
	/** The drag it starts, drops and cancels (see `createRoleDrag`). */
	drag: Pick<
		ReturnType<typeof createRoleDrag>,
		'state' | 'available' | 'start' | 'drop' | 'cancel'
	>;
	/** The option index of the drop place at a point, if any (the ladder's hit test). */
	hitTest(x: number, y: number): number | null;
	/** Called whenever the pointer or the highlighted place changes. */
	onChange(view: RoleDragPointerView): void;
}

/**
 * Turns pointer events on the ladder into a drag: a left mouse press on a handle becomes a drag
 * once the pointer moves `ROLE_DRAG_THRESHOLD` pixels, and a release drops the role only on the
 * highlighted place. A place is highlighted only by the pointer moving onto it on purpose: once
 * the places are loaded (unless the drag is already that far from its press), and again whenever a
 * scroll moves the highlighted place from under the pointer, the pointer must move
 * `ROLE_DRAG_ARM_DISTANCE` pixels from where it was before anything under it is highlighted. A
 * scroll alone never highlights a place. So a place that was under the pointer when it appeared
 * never takes a drop from a nudge, and a release before that cancels. Anything else cancels too: a release elsewhere, a
 * released button seen on a move, Escape, a cancelled pointer or the window losing focus.
 */
export function createRoleDragPointer(options: RoleDragPointerOptions) {
	const { drag, hitTest, onChange } = options;
	let press: {
		role: DraggedRole;
		pointerId: number;
		x: number;
		y: number;
		started: boolean;
	} | null = null;
	let pointer: { x: number; y: number } | null = null;
	let hovered: number | null = null;
	/**
	 * Where the pointer was when the places appeared or a highlighted place left it; null before
	 * the places loaded. Nothing is highlighted until the pointer moves far enough from it.
	 */
	let settledAt: { x: number; y: number } | null = null;
	/** Whether the pointer moved far enough from `settledAt` to highlight places. */
	let armed = false;

	function set(nextPointer: typeof pointer, nextHovered: number | null) {
		if (nextPointer === pointer && nextHovered === hovered) return;
		pointer = nextPointer;
		hovered = nextHovered;
		onChange({ pointer, hovered });
	}

	/** Holds off highlighting until the pointer moves on from `at`. */
	function settle(at: { x: number; y: number }) {
		settledAt = at;
		armed = false;
	}

	/**
	 * The place to highlight with the pointer at `at`. When the places first appear, a drag already
	 * the arm distance from its press highlights the place under it, and a shorter one waits for
	 * the pointer to move on. After that only a move (`moved`) highlights a new place; a refresh
	 * keeps the highlighted place while it is still under the pointer, and once it is gone clears
	 * it and waits for the pointer to move on again. A refresh with nothing highlighted changes
	 * nothing, so the moves made between refreshes still add up.
	 */
	function placeAt(at: { x: number; y: number }, moved: boolean): number | null {
		if (drag.state.phase !== 'ready') {
			settledAt = null;
			armed = false;
			return null;
		}
		const hit = hitTest(at.x, at.y);
		if (settledAt === null) {
			// The places just appeared. A drag already the arm distance from its press is
			// deliberate: the pointer was taken there on purpose, and since the places float over
			// the ladder nothing slid under it, so it is armed now. A shorter one may be a nudge
			// on the handle: what is under it now was not pointed at.
			if (press && Math.hypot(at.x - press.x, at.y - press.y) >= ROLE_DRAG_ARM_DISTANCE) {
				settledAt = at;
				armed = true;
				return hit;
			}
			settle(at);
			return null;
		}
		if (!moved) {
			if (hit !== null && hit === hovered) return hit;
			// Only a lost highlight holds off the next one; otherwise the moves made between
			// refreshes (an auto-scroll refreshes every frame) still add up to the arm distance.
			if (hovered !== null) settle(at);
			return null;
		}
		if (!armed) {
			armed = Math.hypot(at.x - settledAt.x, at.y - settledAt.y) >= ROLE_DRAG_ARM_DISTANCE;
		}
		return armed ? hit : null;
	}

	function end() {
		press = null;
		settledAt = null;
		armed = false;
		set(null, null);
	}

	/** Ends the press; a drag it started is cancelled. */
	function cancel(): void {
		if (!press) return;
		const started = press.started;
		end();
		if (started) drag.cancel();
	}

	return {
		/** Whether a press on a handle is in progress. */
		get pressed(): boolean {
			return press !== null;
		},

		/**
		 * A press on a role's handle. Returns true when it is taken (the caller then keeps the
		 * pointer); a touch, pen, other button, role without an id, or a press while a drag runs,
		 * saves or waits for a rate limit is ignored.
		 */
		down(role: Pick<AdminRole, 'id' | 'name'>, event: RoleDragPointerEvent): boolean {
			if (event.pointerType !== 'mouse' || event.button !== 0) return false;
			if (press || !role.id || !drag.available) return false;
			const { x, y, pointerId } = event;
			press = { role: { id: role.id, name: role.name }, pointerId, x, y, started: false };
			return true;
		},

		move(event: RoleDragPointerEvent): void {
			if (!press || event.pointerId !== press.pointerId) return;
			// The release was missed (outside the window, say): the button is up, so it is over.
			if (((event.buttons ?? 0) & 1) === 0) {
				cancel();
				return;
			}
			if (!press.started) {
				if (Math.hypot(event.x - press.x, event.y - press.y) < ROLE_DRAG_THRESHOLD) return;
				press.started = true;
				const current = press;
				void drag.start(current.role).then((started) => {
					if (!started && press === current) end();
				});
			}
			const at = { x: event.x, y: event.y };
			set(at, placeAt(at, true));
		},

		up(event: RoleDragPointerEvent): void {
			if (!press || event.pointerId !== press.pointerId) return;
			const started = press.started;
			// Only the highlighted place, and only while it is still under the pointer.
			const shown = hovered;
			const index = started && shown !== null ? hitTest(event.x, event.y) : null;
			const ready = drag.state.phase === 'ready';
			end();
			if (started) void drag.drop(ready && index !== null && index === shown ? index : null);
		},

		/** A cancelled pointer: ends the press if it is ours. */
		pointerCancel(event: Pick<RoleDragPointerEvent, 'pointerId'>): void {
			if (press && event.pointerId === press.pointerId) cancel();
		},

		/** Escape, the window losing focus or the page closing. */
		cancel,

		/**
		 * Checks the place under the still pointer after the ladder changed under it: the places
		 * loaded, the page scrolled or auto-scrolled. Once the places loaded it highlights the
		 * place under a drag already the arm distance from its press; otherwise it never
		 * highlights a new place: one that is no longer under the pointer is cleared, and the
		 * pointer must move on before the next.
		 */
		refresh(): void {
			if (press?.started && pointer) set(pointer, placeAt(pointer, false));
		}
	};
}

/**
 * What the ladder rows need of a drag: the handle's pointer-down, the dragged role and the drop
 * targets. Given only on a fine pointer that can hover (a mouse), so touch and keyboard users see
 * no handle and keep Move.
 */
export interface RoleLadderDrag {
	/** Starts a drag from a role's handle; the ladder follows the pointer from there. */
	begin(role: AdminRole, event: PointerEvent): void;
	/** The id of the role being dragged or saved, if any. */
	draggedRoleId?: string;
	/** Whether the dragged role's move is saving (its card is then marked busy). */
	saving: boolean;
	/** Whether no drag can start now: one runs or saves, or a rate limit is waited out. */
	disabled: boolean;
	/** The seconds left of a rate-limit wait, shown on the handles; 0 without one. */
	waitSeconds: number;
	/** Where the dragged role can be dropped (none while its places load). */
	targets: RoleDropTargets;
	/** The option index of the place under the pointer, if any. */
	hovered: number | null;
}
