<script lang="ts">
	import { GripVertical, Loader2 } from '@lucide/svelte';
	import { cn } from '#lib/utils';
	import * as m from '#lib/paraglide/messages';
	import type { DraggedRole, RoleLadderDrag } from './role-drag';
	interface Props {
		role: DraggedRole;
		drag: RoleLadderDrag;
	}
	let { role, drag }: Props = $props();
	let dragged = $derived(drag.draggedRoleId === role.id);
	let saving = $derived(dragged && drag.saving);
</script>

<!-- Mouse shortcut only. The visible Move button is available to every input method. -->
<span
	aria-hidden="true"
	data-drag-handle
	title={drag.waitSeconds
		? m.common_waitSeconds({ seconds: drag.waitSeconds })
		: m.admin_roles_dragHandle()}
	class={cn(
		'relative z-10 -my-2.5 -ms-2 flex h-11 w-7 shrink-0 items-center justify-center rounded-md text-muted-foreground select-none',
		dragged && !saving
			? 'cursor-grabbing'
			: drag.disabled
				? 'cursor-default'
				: 'cursor-grab hover:bg-muted hover:text-foreground active:cursor-grabbing'
	)}
	onpointerdown={(event) => drag.begin(role, event)}
>
	{#if saving}
		<Loader2 class="size-4 motion-safe:animate-spin" />
	{:else}
		<GripVertical class="size-4" />
	{/if}
</span>
