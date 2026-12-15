<script lang="ts">
	import { EmptyState } from '#lib/components/common/index.ts';
	import { GripVertical, Loader2, Shield } from '@lucide/svelte';
	import { MediaQuery } from 'svelte/reactivity';
	import { onDestroy, tick } from 'svelte';
	import { createCooldown, type Cooldown } from '#lib/state/index.ts';
	import type { AdminRole, CallerRoleAuthority } from '#lib/types/index.ts';
	import {
		getCallerPinRank,
		getRoleDragScrollStep,
		getRoleDropTargets,
		getRoleLadderLevels,
		getYouAreHerePlacement,
		NO_ROLE_DROP_TARGETS,
		ROLE_DRAG_POINTER_QUERY
	} from '#lib/utils/index.ts';
	import * as m from '#lib/paraglide/messages.js';
	import {
		createRoleDrag,
		createRoleDragPointer,
		IDLE_ROLE_DRAG,
		type RoleDragPointerEvent,
		type RoleDragPointerView,
		type RoleDragState,
		type RoleLadderDrag
	} from './role-drag';
	import NoAuthorityLevel from './NoAuthorityLevel.svelte';
	import RoleLadderSection from './RoleLadderSection.svelte';
	import RoleScopeBoundary from './RoleScopeBoundary.svelte';
	import YouAreHereMarker from './YouAreHereMarker.svelte';

	interface Props {
		/** The roles list, in the server's order (rank descending, then name). */
		roles: AdminRole[];
		/**
		 * The caller authority, or null when it did not load: then there is no marker and only
		 * the highest held roles get the "You" pin.
		 */
		authority: CallerRoleAuthority | null;
		/**
		 * Opens the Move dialog for a role; without it no role shows a Move button. With it, on a
		 * mouse, the roles with Move can also be dragged to a new place.
		 */
		onMove?: (role: AdminRole) => void;
		/**
		 * The rate-limit cooldown of moves, shared with the Move dialog so a limit hit by one way
		 * of moving holds the other too. No drag starts while it runs.
		 */
		cooldown?: Cooldown;
	}

	let { roles, authority, onMove, cooldown = createCooldown() }: Props = $props();

	let levels = $derived(getRoleLadderLevels(roles));
	let placement = $derived(authority ? getYouAreHerePlacement(levels, authority.rank) : undefined);
	let pinRank = $derived(getCallerPinRank(roles, authority));
	let hasPlatform = $derived(levels.platform.length > 0);
	let markerAfterNoAuthority = $derived(placement?.section === 'noAuthority');

	// Drag and drop: a shortcut for Move on a mouse only. Touch, keyboard and screen reader users
	// move roles with Move; the server markup has no handles (the media query starts false).
	const mouse = new MediaQuery(ROLE_DRAG_POINTER_QUERY, false);
	const reducedMotion = new MediaQuery('(prefers-reduced-motion: reduce)', false);
	let dragState = $state<RoleDragState>(IDLE_ROLE_DRAG);
	let announcement = $state('');
	let view = $state.raw<RoleDragPointerView>({ pointer: null, hovered: null });
	// The cooldown is read when a drag starts, so a later prop change is followed.
	const drag = createRoleDrag({
		onChange: (next) => (dragState = next),
		announce: (message) => (announcement = message),
		get cooldown() {
			return cooldown;
		}
	});
	const pointerDrag = createRoleDragPointer({
		drag,
		hitTest: placeAt,
		onChange: (next) => (view = next)
	});

	/** The ladder, whose scrolling ancestor a drag near its edge scrolls. */
	let ladder = $state<HTMLElement>();

	let dropTargets = $derived(
		dragState.phase === 'ready'
			? getRoleDropTargets(dragState.options, roles)
			: NO_ROLE_DROP_TARGETS
	);
	let hasDropTargets = $derived(
		dropTargets.gaps.size > 0 ||
			dropTargets.levels.size > 0 ||
			dropTargets.noAuthority !== undefined
	);
	/** The pointer height, which alone restarts the edge scrolling. */
	let pointerY = $derived(view.pointer?.y);
	let showGhost = $derived(
		view.pointer !== null && (dragState.phase === 'loading' || dragState.phase === 'ready')
	);

	/** The option index of the drop place under a point, if any. */
	function placeAt(x: number, y: number): number | null {
		const element = document.elementFromPoint(x, y)?.closest<HTMLElement>('[data-role-drop]');
		const index = Number(element?.dataset.roleDrop);
		return element && Number.isInteger(index) ? index : null;
	}

	/** The pointer fields the drag needs. */
	function pointerOf(event: PointerEvent): RoleDragPointerEvent {
		const { pointerId, pointerType, button, buttons, clientX: x, clientY: y } = event;
		return { pointerId, pointerType, button, buttons, x, y };
	}

	function begin(role: AdminRole, event: PointerEvent) {
		if (!pointerDrag.down(role, pointerOf(event))) return;
		// No text selection or native drag from the handle; the capture keeps the release with us.
		event.preventDefault();
		(event.currentTarget as HTMLElement | null)?.setPointerCapture(event.pointerId);
	}

	function handleKeyDown(event: KeyboardEvent) {
		if (event.key !== 'Escape' || !pointerDrag.pressed) return;
		event.preventDefault();
		pointerDrag.cancel();
	}

	// The places rendered (as overlays, so nothing moved): a drag already far from its press takes
	// the place under the pointer; after a shorter one only a deliberate move from where the pointer
	// is now highlights a place (see `createRoleDragPointer`).
	$effect(() => {
		void dropTargets;
		void tick().then(() => pointerDrag.refresh());
	});

	// No text selection while a role is dragged, and a scroll clears a highlight it moved away.
	$effect(() => {
		if (!showGhost) return;
		const refresh = () => pointerDrag.refresh();
		document.documentElement.classList.add('select-none');
		document.addEventListener('scroll', refresh, { capture: true, passive: true });
		return () => {
			document.documentElement.classList.remove('select-none');
			document.removeEventListener('scroll', refresh, { capture: true });
		};
	});

	// Near the top or bottom of the scrolled area, the page scrolls so every place can be reached;
	// slower under reduced motion.
	$effect(() => {
		const y = pointerY;
		if (dragState.phase !== 'ready' || y === undefined || !ladder) return;
		const scroller = getScrollParent(ladder);
		const maxStep = reducedMotion.current ? 4 : 16;
		let frame = 0;
		const step = () => {
			const rect = scroller.getBoundingClientRect();
			const top = scroller === document.scrollingElement ? 0 : Math.max(rect.top, 0);
			const bottom =
				scroller === document.scrollingElement
					? window.innerHeight
					: Math.min(rect.bottom, window.innerHeight);
			const delta = getRoleDragScrollStep(y, top, bottom, maxStep);
			const before = scroller.scrollTop;
			if (delta !== 0) scroller.scrollBy({ top: delta, behavior: 'instant' });
			// Away from the edges, or at the end of the page: nothing more to scroll.
			if (scroller.scrollTop === before) return;
			pointerDrag.refresh();
			frame = requestAnimationFrame(step);
		};
		frame = requestAnimationFrame(step);
		return () => cancelAnimationFrame(frame);
	});

	/** The nearest ancestor that scrolls vertically, else the page. */
	function getScrollParent(element: HTMLElement): Element {
		for (let node = element.parentElement; node; node = node.parentElement) {
			const { overflowY } = getComputedStyle(node);
			if ((overflowY === 'auto' || overflowY === 'scroll') && node.scrollHeight > node.clientHeight)
				return node;
		}
		return document.scrollingElement ?? document.documentElement;
	}

	onDestroy(() => pointerDrag.cancel());

	let ladderDrag = $derived<RoleLadderDrag | undefined>(
		onMove && mouse.current
			? {
					begin,
					draggedRoleId: dragState.phase === 'idle' ? undefined : dragState.role.id,
					saving: dragState.phase === 'saving',
					disabled: dragState.phase !== 'idle' || cooldown.active,
					waitSeconds: cooldown.active ? cooldown.remaining : 0,
					targets: dropTargets,
					hovered: view.hovered
				}
			: undefined
	);

	/** The marker index for a section, or undefined when the marker is elsewhere. */
	function markerIndexFor(section: 'platform' | 'tenant'): number | undefined {
		return placement && placement.section === section ? placement.index : undefined;
	}
</script>

<svelte:window
	onpointermove={(event) => pointerDrag.move(pointerOf(event))}
	onpointerup={(event) => pointerDrag.up(pointerOf(event))}
	onpointercancel={(event) => pointerDrag.pointerCancel(event)}
	onkeydown={handleKeyDown}
	onblur={() => pointerDrag.cancel()}
/>

<!-- Says what a drag did, for screen reader users who use a mouse. -->
<p class="sr-only" role="status" aria-live="polite">{announcement}</p>

{#if showGhost && view.pointer && dragState.phase !== 'idle'}
	<!-- The lifted card under the pointer. Pointer coordinates are physical, so it is placed with
	     left/top; it ignores the pointer so the places under it can be hit-tested. -->
	<div
		aria-hidden="true"
		class="pointer-events-none fixed z-50 flex max-w-72 items-center gap-2 rounded-xl border-2 border-primary bg-card px-3 py-2 text-sm text-card-foreground shadow-lg motion-safe:-rotate-1"
		style:left="{view.pointer.x + 12}px"
		style:top="{view.pointer.y + 8}px"
	>
		<GripVertical class="size-4 shrink-0 text-muted-foreground" />
		<span class="min-w-0 truncate font-semibold">{dragState.role.name}</span>
		<span class="flex shrink-0 items-center gap-1 text-xs text-muted-foreground">
			{#if dragState.phase === 'loading'}
				<Loader2 class="size-3.5 motion-safe:animate-spin" />
				{m.admin_roles_moveLoading()}
			{:else if hasDropTargets}
				{m.admin_roles_dragHint()}
			{:else}
				{m.admin_roles_dragNoPlaces()}
			{/if}
		</span>
	</div>
{/if}

{#if roles.length === 0}
	<EmptyState icon={Shield} message={m.admin_roles_noResults()} />
{:else}
	<div class="min-w-0" bind:this={ladder}>
		{#if hasPlatform}
			<RoleLadderSection
				title={m.admin_roles_platformScope()}
				hint={m.admin_roles_platformScopeHint()}
				listLabel={m.admin_roles_platformLadderLabel()}
				levels={levels.platform}
				markerAuthority={markerIndexFor('platform') !== undefined
					? (authority ?? undefined)
					: undefined}
				markerIndex={markerIndexFor('platform')}
				{pinRank}
				{onMove}
			/>
			<RoleScopeBoundary />
		{/if}
		<RoleLadderSection
			title={m.admin_roles_tenantScope()}
			hint={m.admin_roles_tenantScopeHint()}
			listLabel={m.admin_roles_tenantLadderLabel()}
			levels={levels.tenant}
			markerAuthority={markerIndexFor('tenant') !== undefined
				? (authority ?? undefined)
				: undefined}
			markerIndex={markerIndexFor('tenant')}
			{pinRank}
			{onMove}
			drag={ladderDrag}
		>
			{#snippet footer()}
				<NoAuthorityLevel
					roles={levels.noAuthority}
					{pinRank}
					{onMove}
					drag={ladderDrag}
					last={!markerAfterNoAuthority}
				/>
				{#if markerAfterNoAuthority && authority}
					<YouAreHereMarker {authority} last />
				{/if}
			{/snippet}
		</RoleLadderSection>
	</div>
{/if}
