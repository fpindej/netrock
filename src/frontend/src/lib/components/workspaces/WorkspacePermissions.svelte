<script lang="ts">
	import { Check } from '@lucide/svelte';
	import { groupWorkspacePermissions } from './permission-groups';
	import { workspacePermissionLabel } from './permission-label';
	interface Props {
		permissions: string[];
	}
	let { permissions }: Props = $props();
</script>

<div class="@container">
	<div class="grid gap-4 text-sm @md:grid-cols-2">
		{#each groupWorkspacePermissions(permissions) as group (group.category)}
			<div class="min-w-0">
				<p class="mb-1.5 font-semibold">{group.category}</p>
				<ul class="space-y-1.5">
					{#each group.permissions as code (code)}
						<li class="flex items-start gap-2 wrap-anywhere">
							<Check class="mt-0.5 size-4 shrink-0 text-primary" aria-hidden="true" />
							{workspacePermissionLabel(code)}
						</li>
					{/each}
				</ul>
			</div>
		{/each}
	</div>
</div>
