<script lang="ts">
	import type { Snippet } from 'svelte';
	import { KeyRound, Users } from '@lucide/svelte';
	import type { WorkspaceRole } from '#lib/types';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		role: WorkspaceRole;
		/** The caller's affordances for this role (inspect, edit, technical details). */
		actions: Snippet<[WorkspaceRole]>;
	}

	let { role, actions }: Props = $props();
</script>

<!-- A concise card in the platform ladder style (see admin `RoleLadderItem`), without placement,
     authority or status: workspace order is shown, never what it allows. -->
<article
	aria-labelledby={'workspace-role-' + role.id}
	class="flex h-full flex-col gap-2 rounded-xl border bg-card p-4 text-card-foreground shadow-sm"
>
	<h3 id={'workspace-role-' + role.id} class="font-semibold wrap-anywhere">
		<bdi>{role.name}</bdi>
	</h3>
	<div class="flex flex-wrap gap-x-4 gap-y-1 text-sm text-muted-foreground">
		<span class="flex items-center gap-1.5">
			<Users class="size-3.5 shrink-0" aria-hidden="true" />
			{m.workspace_roles_memberCount({ count: role.holderCount })}
		</span>
		<span class="flex items-center gap-1.5">
			<KeyRound class="size-3.5 shrink-0" aria-hidden="true" />
			{m.workspace_roles_permissionCount({ count: role.permissions.length })}
		</span>
	</div>
	<div class="mt-auto space-y-2 pt-1">
		{@render actions(role)}
	</div>
</article>
