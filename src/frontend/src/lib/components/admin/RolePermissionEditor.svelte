<script lang="ts">
	import { Checkbox } from '#lib/components/ui/checkbox/index.ts';
	import { Label } from '#lib/components/ui/label/index.ts';
	import { Lock } from '@lucide/svelte';
	import type { PermissionGroup } from '#lib/types/index.ts';
	import { cn } from '#lib/utils/index.ts';
	import * as m from '#lib/paraglide/messages.js';

	interface Props {
		permissionGroups: PermissionGroup[];
		selected: string[];
		disabled?: boolean;
		/**
		 * The permissions the caller may grant (`grantablePermissions`): any other one is locked
		 * with a "You do not hold this" reason. `null` when the editor is read-only as a whole, so
		 * no row claims a reason the caller cannot act on. Required, so every consumer decides.
		 */
		grantable: ReadonlySet<string> | null;
		onchange: (permissions: string[]) => void;
	}

	let { permissionGroups, selected, disabled = false, grantable, onchange }: Props = $props();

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
	{#each permissionGroups as group (group.category)}
		<div>
			<h4 class="mb-3 text-sm font-semibold">{group.category}</h4>
			<div class="grid gap-3 sm:grid-cols-2">
				{#each group.permissions as permission (permission)}
					{@const unheld = isUnheld(permission)}
					<Label
						for="perm-{permission}"
						class={cn(
							'flex min-h-11 min-w-0 items-center gap-3 rounded-md border px-3 py-2 text-sm leading-snug font-normal',
							unheld && 'text-muted-foreground'
						)}
					>
						<Checkbox
							id="perm-{permission}"
							checked={selected.includes(permission)}
							disabled={disabled || unheld}
							aria-labelledby="perm-{permission}-name"
							aria-describedby={unheld ? `perm-${permission}-reason` : undefined}
							onCheckedChange={() => togglePermission(permission)}
						/>
						<!-- The reason stays under the id at every width: beside it, a narrow two-column cell
						     would squeeze the id into a sliver. -->
						<span class="flex min-w-0 flex-1 flex-col gap-0.5">
							<!-- The name alone labels the checkbox, so the reason is announced once, as its
							     description, not also as part of the name. -->
							<span id="perm-{permission}-name" class="min-w-0 font-mono [overflow-wrap:anywhere]">
								{permission}
							</span>
							{#if unheld}
								<span
									id="perm-{permission}-reason"
									class="flex items-center gap-1 text-xs text-muted-foreground"
								>
									<Lock class="size-3" aria-hidden="true" />
									{m.admin_roles_youDoNotHold()}
								</span>
							{/if}
						</span>
					</Label>
				{/each}
			</div>
		</div>
	{/each}
</div>
