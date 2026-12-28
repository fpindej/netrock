<script lang="ts" module>
	/** One headed group of permission keys, in display order. */
	export interface PermissionGridGroup {
		/** The group heading; also its keyed identity, so it must be unique per grid. */
		category: string;
		permissions: string[];
	}
</script>

<script lang="ts">
	import { Checkbox } from '#lib/components/ui/checkbox';
	import { Label } from '#lib/components/ui/label';
	import { Lock } from '@lucide/svelte';
	import { cn } from '#lib/utils';

	interface Props {
		groups: PermissionGridGroup[];
		selected: string[];
		disabled?: boolean;
		/**
		 * The permissions the caller may grant: any other one is locked with `unheldReason`. `null`
		 * when nothing is locked per row (a read-only grid, or every listed key is grantable).
		 * Required, so every consumer decides.
		 */
		grantable: ReadonlySet<string> | null;
		/** The text shown under a locked row. Needed only when `grantable` is not `null`. */
		unheldReason?: string;
		/**
		 * Prefix of every element id. Two grids on one page need different prefixes, or their
		 * checkboxes and labels collide.
		 */
		idPrefix?: string;
		/**
		 * The visible name of a permission and the accessible name of its checkbox. Without it the
		 * raw key is shown in a monospace font.
		 */
		label?: (permission: string) => string;
		onchange: (permissions: string[]) => void;
	}

	let {
		groups,
		selected,
		disabled = false,
		grantable,
		unheldReason = '',
		idPrefix = 'perm',
		label,
		onchange
	}: Props = $props();

	/** Whether a permission is locked because the caller does not hold it. */
	function isUnheld(permission: string): boolean {
		return grantable !== null && !grantable.has(permission);
	}

	function togglePermission(permission: string) {
		if (disabled || isUnheld(permission)) return;
		const next = selected.includes(permission)
			? selected.filter((p) => p !== permission)
			: [...selected, permission];
		onchange(next);
	}
</script>

<div class="space-y-6">
	{#each groups as group (group.category)}
		<div>
			<h3 class="mb-3 text-sm font-semibold">{group.category}</h3>
			<div class="grid gap-3 sm:grid-cols-2">
				{#each group.permissions as permission (permission)}
					{@const unheld = isUnheld(permission)}
					{@const id = `${idPrefix}-${permission}`}
					<Label
						for={id}
						class={cn(
							'flex min-h-11 min-w-0 items-center gap-3 rounded-md border px-3 py-2 text-sm leading-snug font-normal',
							unheld && 'text-muted-foreground'
						)}
					>
						<Checkbox
							{id}
							checked={selected.includes(permission)}
							disabled={disabled || unheld}
							aria-labelledby="{id}-name"
							aria-describedby={unheld ? `${id}-reason` : undefined}
							onCheckedChange={() => togglePermission(permission)}
						/>
						<!-- The reason stays under the name at every width: beside it, a narrow two-column cell
						     would squeeze the name into a sliver. -->
						<span class="flex min-w-0 flex-1 flex-col gap-0.5">
							<!-- The name alone labels the checkbox, so the reason is announced once, as its
							     description, not also as part of the name. -->
							<span
								id="{id}-name"
								class={cn('min-w-0 [overflow-wrap:anywhere]', !label && 'font-mono')}
							>
								{label ? label(permission) : permission}
							</span>
							{#if unheld}
								<span
									id="{id}-reason"
									class="flex items-center gap-1 text-xs text-muted-foreground"
								>
									<Lock class="size-3" aria-hidden="true" />
									{unheldReason}
								</span>
							{/if}
						</span>
					</Label>
				{/each}
			</div>
		</div>
	{/each}
</div>
