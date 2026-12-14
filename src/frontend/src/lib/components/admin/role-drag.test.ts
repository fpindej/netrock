import { beforeEach, describe, expect, it, vi } from 'vitest';
import { invalidateAll } from '$app/navigation';
import type { RolePlacementOption } from '$lib/types';
import type { RolePlacementResult } from './role-placement';
import type { RoleDragPointerView, RoleDragState } from './role-drag';

const { GET, PUT, toastError, toastSuccess } = vi.hoisted(() => ({
	GET: vi.fn(),
	PUT: vi.fn(),
	toastError: vi.fn(),
	toastSuccess: vi.fn()
}));

vi.mock('$lib/api/client', () => ({ browserClient: { GET, PUT } }));
vi.mock('$lib/components/ui/sonner', () => ({
	toast: { error: toastError, success: toastSuccess }
}));

const { createRoleDrag, createRoleDragPointer, getRoleDropFeedback, IDLE_ROLE_DRAG } =
	await import('./role-drag');

const AUDITOR = { id: 'role-auditor', name: 'Auditor' };

/** Creates a place: open unless overridden. */
function place(overrides: Partial<RolePlacementOption> = {}): RolePlacementOption {
	return {
		anchorRoleId: 'role-user',
		anchorRoleName: 'User',
		placement: 'SameAs',
		canPlace: true,
		lockReason: null,
		isCurrent: false,
		respacedRoleCount: 0,
		...overrides
	};
}

const JOIN_USER = place();
const LOCKED = place({
	anchorRoleId: 'role-admin',
	canPlace: false,
	lockReason: 'AtOrAboveCallerRank'
});
const CURRENT = place({
	anchorRoleId: null,
	canPlace: false,
	lockReason: 'CurrentPosition',
	isCurrent: true
});
const OPTIONS = [LOCKED, CURRENT, JOIN_USER];

/** A successful places load. */
function placesLoaded(options: RolePlacementOption[] = OPTIONS) {
	return {
		response: new Response(null, { status: 200 }),
		data: { roleId: AUDITOR.id, currentRank: 110, options }
	};
}

/** A ProblemDetails failure as the typed client returns it. */
function problem(status: number, code: string, headers: Record<string, string> = {}) {
	return {
		response: new Response(null, { status, headers }),
		error: { status, title: 'Error', detail: 'Server detail', code }
	};
}

/** A drag with recorded states and announcements. */
function setup(cooldownActive = false) {
	const states: string[] = [];
	const announced: string[] = [];
	const cooldown = { active: cooldownActive, start: vi.fn() };
	const drag = createRoleDrag({
		onChange: (state) => states.push(state.phase),
		announce: (message) => announced.push(message),
		cooldown
	});
	return { drag, states, announced, cooldown };
}

/** A promise with its resolver, to hold a request open. */
function deferred<T>() {
	let resolve!: (value: T) => void;
	const promise = new Promise<T>((done) => (resolve = done));
	return { promise, resolve };
}

beforeEach(() => {
	vi.clearAllMocks();
});

describe('createRoleDrag', () => {
	it('loads the places when a drag starts and announces it', async () => {
		GET.mockResolvedValue(placesLoaded());
		const { drag, states, announced } = setup();

		await expect(drag.start(AUDITOR)).resolves.toBe(true);

		expect(GET).toHaveBeenCalledWith('/api/v1/admin/roles/{id}/placements', {
			params: { path: { id: AUDITOR.id } }
		});
		expect(states).toEqual(['loading', 'ready']);
		expect(drag.state).toEqual({ phase: 'ready', role: AUDITOR, options: OPTIONS });
		expect(announced).toEqual([
			'Moving Auditor. Drop it on a highlighted place, or press Escape to cancel.'
		]);
	});

	it('moves the role through the same request as the Move dialog on a drop', async () => {
		GET.mockResolvedValue(placesLoaded());
		PUT.mockResolvedValue({
			response: new Response(null, { status: 200 }),
			data: { rank: 100, respacedRoleIds: [] }
		});
		const { drag, states, announced } = setup();
		await drag.start(AUDITOR);

		await drag.drop(2);

		expect(PUT).toHaveBeenCalledWith('/api/v1/admin/roles/{id}/position', {
			params: { path: { id: AUDITOR.id } },
			body: { anchorRoleId: 'role-user', placement: 'SameAs' }
		});
		expect(invalidateAll).toHaveBeenCalled();
		expect(toastSuccess).toHaveBeenCalledWith('Auditor moved');
		expect(states).toEqual(['loading', 'ready', 'saving', 'idle']);
		expect(announced.at(-1)).toBe('Auditor moved');
	});

	it('keeps the drag saving until the move is done, and starts no other drag meanwhile', async () => {
		GET.mockResolvedValue(placesLoaded());
		const put = deferred<unknown>();
		PUT.mockReturnValue(put.promise);
		const { drag } = setup();
		await drag.start(AUDITOR);

		const dropping = drag.drop(2);
		expect(drag.state).toEqual({ phase: 'saving', role: AUDITOR });
		await expect(drag.start({ id: 'role-support', name: 'Support' })).resolves.toBe(false);
		drag.cancel();
		expect(drag.state.phase).toBe('saving');

		put.resolve({ response: new Response(null, { status: 200 }), data: { rank: 100 } });
		await dropping;
		expect(drag.state).toBe(IDLE_ROLE_DRAG);
		expect(PUT).toHaveBeenCalledTimes(1);
	});

	it('reloads and asks to choose again when the roles changed meanwhile', async () => {
		GET.mockResolvedValue(placesLoaded());
		PUT.mockResolvedValue(problem(400, 'roles_position_conflict'));
		const { drag, announced } = setup();
		await drag.start(AUDITOR);

		await drag.drop(2);

		const message = 'Roles changed while you were editing. Choose the place again.';
		expect(invalidateAll).toHaveBeenCalled();
		expect(GET).toHaveBeenCalledTimes(2);
		expect(toastError).toHaveBeenCalledWith(message);
		expect(announced.at(-1)).toBe(message);
		expect(drag.state).toBe(IDLE_ROLE_DRAG);
	});

	it('says why a move failed in a toast', async () => {
		GET.mockResolvedValue(placesLoaded());
		PUT.mockResolvedValue(problem(400, 'roles_position_no_room'));
		const { drag } = setup();
		await drag.start(AUDITOR);

		await drag.drop(2);

		expect(toastError).toHaveBeenCalledWith(
			'There is no room at that place. Choose another place.'
		);
		expect(invalidateAll).not.toHaveBeenCalled();
	});

	it('reloads the roles list when the role no longer exists', async () => {
		GET.mockResolvedValue(placesLoaded());
		PUT.mockResolvedValue(problem(404, 'roles_role_not_found'));
		const { drag } = setup();
		await drag.start(AUDITOR);

		await drag.drop(2);

		expect(invalidateAll).toHaveBeenCalled();
		expect(toastError).toHaveBeenCalledWith('This role no longer exists.');
		expect(drag.state).toBe(IDLE_ROLE_DRAG);
	});

	it('leaves a rate limit to the shared handler and its cooldown', async () => {
		GET.mockResolvedValue(placesLoaded());
		PUT.mockResolvedValue(problem(429, 'rate_limited', { 'Retry-After': '30' }));
		const { drag, cooldown } = setup();
		await drag.start(AUDITOR);

		await drag.drop(2);

		expect(cooldown.start).toHaveBeenCalledWith(30);
		expect(toastSuccess).not.toHaveBeenCalled();
		expect(drag.state).toBe(IDLE_ROLE_DRAG);
	});

	it('starts no drag while the rate-limit cooldown is active', async () => {
		const { drag, states } = setup(true);

		await expect(drag.start(AUDITOR)).resolves.toBe(false);

		expect(GET).not.toHaveBeenCalled();
		expect(states).toEqual([]);
	});

	it('cancels a drop on a locked place, the current place or outside every place', async () => {
		GET.mockResolvedValue(placesLoaded());
		const { drag, announced } = setup();

		for (const index of [0, 1, null, 99]) {
			await drag.start(AUDITOR);
			await drag.drop(index);
			expect(drag.state).toBe(IDLE_ROLE_DRAG);
			expect(announced.at(-1)).toBe('Auditor was not moved.');
		}
		expect(PUT).not.toHaveBeenCalled();
	});

	it('ignores a drop before the places loaded and drops their late answer', async () => {
		const load = deferred<unknown>();
		GET.mockReturnValue(load.promise);
		const { drag, states, announced } = setup();

		const starting = drag.start(AUDITOR);
		await drag.drop(2);
		expect(drag.state).toBe(IDLE_ROLE_DRAG);
		expect(announced.at(-1)).toBe('Auditor was not moved.');

		load.resolve(placesLoaded());
		await starting;
		expect(drag.state).toBe(IDLE_ROLE_DRAG);
		expect(states).toEqual(['loading', 'idle']);
		expect(PUT).not.toHaveBeenCalled();
	});

	it('cancels on Escape, whether the places are loading or loaded', async () => {
		const load = deferred<unknown>();
		GET.mockReturnValueOnce(load.promise).mockResolvedValueOnce(placesLoaded());
		const { drag } = setup();

		const starting = drag.start(AUDITOR);
		drag.cancel();
		load.resolve(placesLoaded());
		await starting;
		expect(drag.state).toBe(IDLE_ROLE_DRAG);

		await drag.start(AUDITOR);
		drag.cancel();
		expect(drag.state).toBe(IDLE_ROLE_DRAG);
		expect(PUT).not.toHaveBeenCalled();
	});

	it('does nothing on a cancel without a drag', () => {
		const { drag, states, announced } = setup();

		drag.cancel();

		expect(states).toEqual([]);
		expect(announced).toEqual([]);
	});

	it('ends the drag and says so when the places could not be loaded', async () => {
		GET.mockResolvedValue({ response: new Response(null, { status: 500 }), data: undefined });
		const { drag, announced } = setup();

		await drag.start(AUDITOR);

		const message = 'Could not load the places this role can move to.';
		expect(drag.state).toBe(IDLE_ROLE_DRAG);
		expect(toastError).toHaveBeenCalledWith(message);
		expect(announced.at(-1)).toBe(message);
	});
});

describe('getRoleDropFeedback', () => {
	it('words every outcome of a move as the Move dialog does', () => {
		const cases: [RolePlacementResult, ReturnType<typeof getRoleDropFeedback>][] = [
			[
				{ status: 'moved' },
				{ toast: { kind: 'success', message: 'Auditor moved' }, announcement: 'Auditor moved' }
			],
			[
				{ status: 'stale', message: 'Stale', options: null },
				{ toast: { kind: 'error', message: 'Stale' }, announcement: 'Stale' }
			],
			[
				{ status: 'gone', message: 'Gone' },
				{ toast: { kind: 'error', message: 'Gone' }, announcement: 'Gone' }
			],
			[
				{ status: 'failed', message: 'Failed' },
				{ toast: { kind: 'error', message: 'Failed' }, announcement: 'Failed' }
			],
			[{ status: 'handled' }, { announcement: 'Failed to move the role' }]
		];

		for (const [result, feedback] of cases) {
			expect(getRoleDropFeedback(result, 'Auditor')).toEqual(feedback);
		}
	});
});

describe('createRoleDragPointer', () => {
	const READY: RoleDragState = { phase: 'ready', role: AUDITOR, options: OPTIONS };

	/** A pointer layer over a stub drag, with a hit test that answers `place` everywhere. */
	function pointerSetup(initial: RoleDragState = READY) {
		const drag = {
			state: initial,
			available: true,
			start: vi.fn(async () => true),
			drop: vi.fn(async () => {}),
			cancel: vi.fn()
		};
		let place: number | null = 2;
		const hitTest = vi.fn(() => place);
		const views: RoleDragPointerView[] = [];
		const pointer = createRoleDragPointer({ drag, hitTest, onChange: (v) => views.push(v) });
		return {
			drag,
			pointer,
			views,
			setPlace: (next: number | null) => (place = next)
		};
	}

	const press = { pointerId: 1, pointerType: 'mouse', button: 0, x: 10, y: 10 };
	/** A move with the main button held. */
	const moveTo = (x: number, y: number, pointerId = 1) => ({ pointerId, buttons: 1, x, y });

	it('takes only a main-button mouse press on a role with an id while no drag runs', () => {
		const { pointer, drag } = pointerSetup();

		expect(pointer.down(AUDITOR, { ...press, pointerType: 'touch' })).toBe(false);
		expect(pointer.down(AUDITOR, { ...press, pointerType: 'pen' })).toBe(false);
		expect(pointer.down(AUDITOR, { ...press, button: 2 })).toBe(false);
		expect(pointer.down({ id: '', name: 'No id' }, press)).toBe(false);
		drag.available = false;
		expect(pointer.down(AUDITOR, press)).toBe(false);
		expect(pointer.pressed).toBe(false);

		drag.available = true;
		expect(pointer.down(AUDITOR, press)).toBe(true);
		expect(pointer.down(AUDITOR, { ...press, pointerId: 2 })).toBe(false);
	});

	it('starts the drag only once the pointer moved 4px', () => {
		const { pointer, drag, views } = pointerSetup();
		pointer.down(AUDITOR, press);

		pointer.move(moveTo(13, 10));
		expect(drag.start).not.toHaveBeenCalled();
		expect(views).toEqual([]);

		pointer.move(moveTo(14, 10));
		expect(drag.start).toHaveBeenCalledWith(AUDITOR);
		// After a short drag, the place under the pointer when the places appear is not highlighted.
		expect(views.at(-1)).toEqual({ pointer: { x: 14, y: 10 }, hovered: null });
	});

	it('drops on a place the pointer moved onto', () => {
		const { pointer, drag, views } = pointerSetup();
		pointer.down(AUDITOR, press);
		pointer.move(moveTo(14, 10));
		pointer.move(moveTo(40, 40));
		expect(views.at(-1)?.hovered).toBe(2);

		pointer.up({ pointerId: 1, x: 40, y: 40 });

		expect(drag.drop).toHaveBeenCalledWith(2);
		expect(pointer.pressed).toBe(false);
	});

	it('cancels a release after the places loaded when nothing was highlighted yet', () => {
		// No refresh ran since the places loaded, so nothing was highlighted at the pointer.
		const { pointer, drag } = pointerSetup({ phase: 'loading', role: AUDITOR });
		pointer.down(AUDITOR, press);
		pointer.move(moveTo(40, 40));
		drag.state = READY;

		pointer.up({ pointerId: 1, x: 40, y: 40 });

		expect(drag.drop).toHaveBeenCalledWith(null);
	});

	it('cancels a nudge on the handle that ends just after the places appear', () => {
		// The bug this guards: press, move 6px, release. The drag starts at 4px, the places render
		// with a level under the pointer, and the last 2px must not make it a drop target.
		const { pointer, drag, views, setPlace } = pointerSetup({ phase: 'loading', role: AUDITOR });
		pointer.down(AUDITOR, press);
		pointer.move(moveTo(14, 10));

		drag.state = READY;
		setPlace(3);
		pointer.refresh();
		pointer.move(moveTo(15, 10));
		pointer.move(moveTo(16, 10));

		pointer.up({ pointerId: 1, x: 16, y: 10 });

		expect(views.every((view) => view.hovered === null)).toBe(true);
		expect(drag.drop).toHaveBeenCalledWith(null);
	});

	it('after a short drag, arms a place under the pointer only once it moves 8px on', () => {
		const { pointer, drag, views, setPlace } = pointerSetup({ phase: 'loading', role: AUDITOR });
		pointer.down(AUDITOR, press);
		pointer.move(moveTo(16, 10));

		drag.state = READY;
		setPlace(3);
		pointer.refresh();
		expect(views.at(-1)?.hovered).toBeNull();

		pointer.move(moveTo(21, 10));
		expect(views.at(-1)?.hovered).toBeNull();

		pointer.move(moveTo(24, 10));
		expect(views.at(-1)).toEqual({ pointer: { x: 24, y: 10 }, hovered: 3 });

		pointer.up({ pointerId: 1, x: 24, y: 10 });
		expect(drag.drop).toHaveBeenCalledWith(3);
	});

	it('drops a drag that went far and stopped before the places loaded on the place under it', () => {
		const { pointer, drag, views, setPlace } = pointerSetup({ phase: 'loading', role: AUDITOR });
		pointer.down(AUDITOR, press);
		pointer.move(moveTo(50, 10));
		expect(views.at(-1)?.hovered).toBeNull();

		drag.state = READY;
		setPlace(3);
		pointer.refresh();
		expect(views.at(-1)).toEqual({ pointer: { x: 50, y: 10 }, hovered: 3 });

		pointer.up({ pointerId: 1, x: 50, y: 10 });
		expect(drag.drop).toHaveBeenCalledWith(3);
	});

	it('adds up the moves made between refreshes, as during an auto-scroll', () => {
		const { pointer, drag, views, setPlace } = pointerSetup({ phase: 'loading', role: AUDITOR });
		pointer.down(AUDITOR, press);
		pointer.move(moveTo(14, 10));
		drag.state = READY;
		setPlace(null);
		pointer.refresh();

		// Each frame scrolls (a refresh with nothing highlighted), then the pointer moves 3px.
		setPlace(3);
		pointer.refresh();
		pointer.move(moveTo(17, 10));
		pointer.refresh();
		pointer.move(moveTo(20, 10));
		expect(views.at(-1)?.hovered).toBeNull();
		pointer.refresh();
		expect(views.at(-1)?.hovered).toBeNull();
		pointer.move(moveTo(23, 10));
		expect(views.at(-1)).toEqual({ pointer: { x: 23, y: 10 }, hovered: 3 });

		pointer.up({ pointerId: 1, x: 23, y: 10 });
		expect(drag.drop).toHaveBeenCalledWith(3);
	});

	it('also holds off the first move that sees the places, before any refresh', () => {
		const { pointer, drag, views } = pointerSetup({ phase: 'loading', role: AUDITOR });
		pointer.down(AUDITOR, press);
		pointer.move(moveTo(14, 10));
		drag.state = READY;

		pointer.move(moveTo(16, 10));
		expect(views.at(-1)?.hovered).toBeNull();

		pointer.up({ pointerId: 1, x: 16, y: 10 });
		expect(drag.drop).toHaveBeenCalledWith(null);
	});

	it('keeps a highlight a scroll leaves under the pointer, and never arms one a scroll brings', () => {
		const { pointer, drag, views, setPlace } = pointerSetup();
		pointer.down(AUDITOR, press);
		pointer.move(moveTo(14, 10));
		pointer.move(moveTo(40, 40));
		expect(views.at(-1)?.hovered).toBe(2);

		pointer.refresh();
		expect(views.at(-1)?.hovered).toBe(2);

		setPlace(3);
		pointer.refresh();
		expect(views.at(-1)?.hovered).toBeNull();

		pointer.move(moveTo(42, 40));
		expect(views.at(-1)?.hovered).toBeNull();
		pointer.up({ pointerId: 1, x: 42, y: 40 });
		expect(drag.drop).toHaveBeenCalledWith(null);
	});

	it('never highlights a place a scroll brings under an armed pointer with nothing highlighted', () => {
		const { pointer, drag, views, setPlace } = pointerSetup();
		setPlace(null);
		pointer.down(AUDITOR, press);
		pointer.move(moveTo(14, 10));
		pointer.move(moveTo(50, 10));
		expect(views.at(-1)?.hovered).toBeNull();

		setPlace(3);
		pointer.refresh();
		expect(views.at(-1)?.hovered).toBeNull();

		pointer.up({ pointerId: 1, x: 50, y: 10 });
		expect(drag.drop).toHaveBeenCalledWith(null);
	});

	it('cancels a release that is no longer on the highlighted place', () => {
		const { pointer, drag, setPlace } = pointerSetup();
		pointer.down(AUDITOR, press);
		pointer.move(moveTo(14, 10));
		pointer.move(moveTo(40, 40));
		setPlace(3);

		pointer.up({ pointerId: 1, x: 40, y: 40 });

		expect(drag.drop).toHaveBeenCalledWith(null);
	});

	it('drops outside every place as a cancel', () => {
		const { pointer, drag, setPlace } = pointerSetup();
		setPlace(null);
		pointer.down(AUDITOR, press);
		pointer.move(moveTo(40, 40));

		pointer.up({ pointerId: 1, x: 40, y: 40 });

		expect(drag.drop).toHaveBeenCalledWith(null);
	});

	it('neither starts nor drops on a click without a drag', () => {
		const { pointer, drag } = pointerSetup();
		pointer.down(AUDITOR, press);

		pointer.up({ pointerId: 1, x: 11, y: 10 });

		expect(drag.start).not.toHaveBeenCalled();
		expect(drag.drop).not.toHaveBeenCalled();
		expect(drag.cancel).not.toHaveBeenCalled();
		expect(pointer.pressed).toBe(false);
	});

	it('cancels on Escape or blur, a cancelled pointer and a release it missed', () => {
		const { pointer, drag, views } = pointerSetup();
		const startDrag = () => {
			pointer.down(AUDITOR, press);
			pointer.move(moveTo(40, 40));
		};

		startDrag();
		pointer.cancel();
		expect(drag.cancel).toHaveBeenCalledTimes(1);
		expect(views.at(-1)).toEqual({ pointer: null, hovered: null });

		startDrag();
		pointer.pointerCancel({ pointerId: 2 });
		expect(pointer.pressed).toBe(true);
		pointer.pointerCancel({ pointerId: 1 });
		expect(drag.cancel).toHaveBeenCalledTimes(2);

		startDrag();
		pointer.move({ pointerId: 1, buttons: 0, x: 50, y: 50 });
		expect(drag.cancel).toHaveBeenCalledTimes(3);
		expect(pointer.pressed).toBe(false);
		expect(drag.drop).not.toHaveBeenCalled();
	});

	it('ignores another pointer, and ends the press when the drag did not start', async () => {
		const { pointer, drag } = pointerSetup();
		drag.start.mockResolvedValue(false);
		pointer.down(AUDITOR, press);

		pointer.move(moveTo(40, 40, 2));
		expect(drag.start).not.toHaveBeenCalled();

		pointer.move(moveTo(40, 40));
		await Promise.resolve();
		await Promise.resolve();
		expect(pointer.pressed).toBe(false);
	});
});
