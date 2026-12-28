<script lang="ts">
	import { onDestroy, type Snippet } from 'svelte';
	import {
		RoleLadderRow,
		RoleLevelGroup,
		RoleLevelNode,
		RoleDropGap,
		RoleDropZone,
		RoleDragSurface,
		RolePlacementDialog
	} from '#lib/components/admin';
	import type { WorkspaceAccess, WorkspaceRole, WorkspaceRoles } from '#lib/types';
	import { groupRolesIntoLevels, mapRoleDropTargets } from '#lib/utils';
	import { createCooldown } from '#lib/state';
	import * as m from '#lib/paraglide/messages';
	import WorkspaceRoleCard from './WorkspaceRoleCard.svelte';

	interface Props {
		workspace: WorkspaceAccess;
		inventory: WorkspaceRoles;
		actions: Snippet<[WorkspaceRole, (role: WorkspaceRole) => void, boolean]>;
	}

	let { workspace, inventory, actions: renderActions }: Props = $props();
	const lifetime = new AbortController();
	onDestroy(() => lifetime.abort());
	const cooldown = createCooldown();
	let open = $state(false);
	let moving = $state<WorkspaceRole | null>(null);
	let roles = $derived(inventory.roles);
	let levels = $derived(groupRolesIntoLevels(roles.filter((r) => r.rank > 0)));
	let base = $derived(roles.filter((r) => r.rank === 0));
	let catalog = $derived({
		tenantId: workspace.tenantId,
		membershipId: workspace.membershipId,
		revision: inventory.revision,
		signal: lifetime.signal
	});
	function move(role: WorkspaceRole) {
		moving = role;
		open = true;
	}
</script>

<RoleDragSurface
	enabled={workspace.isOwner && inventory.canManage}
	{cooldown}
	{catalog}
	targets={(options) => mapRoleDropTargets(options, levels, base, roles.length === 1)}
>
	{#snippet children(drag)}
		<ol aria-label={m.workspace_roles_ladderLabel()}>
			{#each [...levels, base] as level, index (level[0]?.id ?? 'base')}
				{@const bottom = index === levels.length}
				{@const gap = drag?.targets.gaps.get(index)}
				{@const target = bottom ? drag?.targets.noAuthority : drag?.targets.levels.get(index)}
				{#if gap}<RoleDropGap target={gap} active={drag?.hovered === gap.index} />{/if}
				{#if level.length || target}
					{@const last = bottom || (!base.length && index === levels.length - 1)}
					<RoleLadderRow rail={last ? 'end' : 'full'} class={last ? 'pb-0' : undefined}>
						{#snippet node()}<RoleLevelNode />{/snippet}
						<RoleDropZone
							{target}
							active={target !== undefined && drag?.hovered === target.index}
							label={m.admin_roles_dropJoinLevel()}
						>
							{#if bottom}<p class="mb-2 text-sm text-muted-foreground">
									<strong>{m.admin_roles_noAuthority()}</strong> · {m.admin_roles_noAuthorityBody()}
								</p>{/if}
							{#if level.length}
								<RoleLevelGroup roles={level} tieNote={m.workspace_roles_sameLevel()}>
									{#snippet item(role)}
										<WorkspaceRoleCard {role} {drag}>
											{#snippet actions(current)}
												{@render renderActions(current, move, drag?.saving ?? false)}
											{/snippet}
										</WorkspaceRoleCard>
									{/snippet}
								</RoleLevelGroup>
							{/if}
						</RoleDropZone>
					</RoleLadderRow>
				{/if}
			{/each}
		</ol>
	{/snippet}
</RoleDragSurface>
{#if workspace.isOwner && inventory.canManage}
	<RolePlacementDialog bind:open role={moving} {roles} {catalog} {cooldown} />
{/if}
