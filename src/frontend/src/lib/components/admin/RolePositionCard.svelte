<script lang="ts">
	import * as Card from '$lib/components/ui/card';
	import * as Alert from '$lib/components/ui/alert';
	import { Badge } from '$lib/components/ui/badge';
	import { Button } from '$lib/components/ui/button';
	import { ArrowUpDown, Ellipsis, Info, MapPin, TriangleAlert, Users } from '@lucide/svelte';
	import { resolve } from '$app/paths';
	import type { AdminRole, CallerRoleAuthority } from '$lib/types';
	import {
		cn,
		getCallerPinRank,
		getRolePositionImpact,
		getRolePositionList,
		getRolePositionSummary,
		isNoAuthority,
		type MovedRole,
		type PositionedRole
	} from '$lib/utils';
	import * as m from '$lib/paraglide/messages';
	import RolePlacementDialog from './RolePlacementDialog.svelte';

	interface Props {
		/** The role on the page, as the role detail returns it. */
		role: PositionedRole;
		/** The roles list from the admin roles API; empty when it failed to load. */
		roles: AdminRole[];
		/** The roles list failed to load, so only this role's own facts are shown. */
		rolesLoadFailed: boolean;
		/**
		 * The caller authority, `null` when it did not load. Marks the caller's level, as on the
		 * roles page (see `getCallerPinRank`).
		 */
		authority: CallerRoleAuthority | null | undefined;
		userCount: number;
		/**
		 * Whether the server lets the caller move the role (`getRoleEditorState().canMove`). Move is
		 * still left out while the roles list failed to load, as the dialog's preview names the
		 * neighbouring levels from it.
		 */
		canMove: boolean;
	}

	let { role, roles, rolesLoadFailed, authority, userCount, canMove }: Props = $props();

	let roleName = $derived(role.name ?? '');
	let summary = $derived(getRolePositionSummary(roles, role).join(' · '));
	let onNoAuthority = $derived(isNoAuthority(role));
	// From the full list, so this role counts towards the caller's highest held level.
	let pinRank = $derived(getCallerPinRank(roles, authority));
	let list = $derived(getRolePositionList(roles, role, pinRank));
	let impact = $derived(getRolePositionImpact(roles, role));

	let showsMove = $derived(canMove && !rolesLoadFailed);
	let moveOpen = $state(false);
	/**
	 * Set once on click, as on the roles page. A derived object would be new after every reload of
	 * the page data, and the dialog would restart in the middle of a move.
	 */
	let movedRole = $state<MovedRole | null>(null);

	function openMove() {
		movedRole = { id: role.id, name: role.name };
		moveOpen = true;
	}
</script>

{#snippet moreLevels(text: string)}
	<li class="flex items-center gap-1.5 px-3 text-xs text-muted-foreground">
		<Ellipsis class="size-3.5 shrink-0" aria-hidden="true" />
		{text}
	</li>
{/snippet}

{#snippet youBadge()}
	<Badge class="shrink-0 gap-1">
		<MapPin class="size-3" aria-hidden="true" />
		{m.admin_roles_you()}
	</Badge>
{/snippet}

<Card.Root>
	<Card.Header>
		<Card.Title>{m.admin_roles_positionTitle()}</Card.Title>
		<Card.Description>{m.admin_roles_positionDescription()}</Card.Description>
	</Card.Header>
	<Card.Content class="space-y-4">
		{#if rolesLoadFailed}
			<Alert.Root>
				<TriangleAlert class="h-4 w-4" aria-hidden="true" />
				<Alert.Description>{m.admin_roles_positionRolesUnavailable()}</Alert.Description>
			</Alert.Root>
		{:else}
			<div class="space-y-1">
				<p class="font-medium [overflow-wrap:anywhere]">{summary}</p>
				{#if onNoAuthority}
					<p class="text-sm text-muted-foreground">{m.admin_roles_noAuthorityBody()}</p>
				{/if}
			</div>
		{/if}

		{#if showsMove}
			<Button
				variant="outline"
				class="min-h-11 w-full gap-1.5 sm:w-auto"
				aria-label={m.admin_roles_moveRoleNamed({ name: roleName })}
				onclick={openMove}
			>
				<ArrowUpDown class="size-4" aria-hidden="true" />
				{m.admin_roles_move()}
			</Button>
		{/if}

		{#if !rolesLoadFailed}
			<ol class="space-y-1" aria-label={m.admin_roles_positionListLabel({ role: roleName })}>
				{#if list.moreAbove}
					{@render moreLevels(m.admin_roles_positionMoreAbove())}
				{/if}
				{#each list.levels as level (level.key)}
					<!-- The hidden lower levels sit above No authority, which always closes a tenant list. -->
					{#if level.noAuthority && list.moreBelow}
						{@render moreLevels(m.admin_roles_positionMoreBelow())}
					{/if}
					<li
						class={cn(
							'flex min-h-11 min-w-0 flex-wrap items-center gap-x-3 gap-y-1 rounded-md px-3 py-1.5 text-sm',
							level.isOwn ? 'border-2 border-foreground' : 'border border-transparent',
							level.noAuthority && !level.isOwn && 'border-dashed border-border'
						)}
						aria-current={level.isOwn ? 'true' : undefined}
					>
						{#if level.noAuthority}
							<span class="shrink-0 text-xs font-semibold text-muted-foreground">
								{m.admin_roles_noAuthority()}
							</span>
						{/if}
						{#if level.isOwn}
							<span class="min-w-0 font-semibold [overflow-wrap:anywhere]">{roleName}</span>
							<span class="shrink-0 text-xs text-muted-foreground">
								{m.admin_roles_thisRole()}
							</span>
						{/if}
						{#each level.roles as other, index (other.id)}
							<!-- Roles on one level read as "A / B", as in the mock; the slash is visual only. -->
							{#if index > 0 || level.isOwn}
								<span class="shrink-0 text-muted-foreground" aria-hidden="true">/</span>
							{/if}
							<!-- eslint-disable svelte/no-navigation-without-resolve -- href is pre-resolved -->
							<a
								href={resolve(`/admin/roles/${other.id}`)}
								class="inline-flex min-h-11 min-w-0 items-center rounded-md px-1 [overflow-wrap:anywhere] underline decoration-muted-foreground/50 underline-offset-4 hover:decoration-foreground focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
							>
								{other.name}
							</a>
							<!-- eslint-enable svelte/no-navigation-without-resolve -->
						{/each}
						{#if level.moreCount > 0}
							<span class="text-xs text-muted-foreground">
								{m.admin_roles_moreCount({ count: level.moreCount })}
							</span>
						{/if}
						{#if level.noAuthority && !level.isOwn && level.roles.length === 0}
							<span class="text-xs text-muted-foreground">
								{m.admin_roles_noAuthorityStart()}
							</span>
						{/if}
						{#if level.hasCaller}
							<span class="ms-auto flex shrink-0 items-center">{@render youBadge()}</span>
						{/if}
					</li>
				{/each}
				{#if list.moreBelow && !list.levels.some((level) => level.noAuthority)}
					{@render moreLevels(m.admin_roles_positionMoreBelow())}
				{/if}
			</ol>

			<Alert.Root role="note" class="bg-muted/50">
				<Info class="h-4 w-4" aria-hidden="true" />
				<Alert.Description class="min-w-0 space-y-1 [overflow-wrap:anywhere]">
					<p>{impact.outranks}</p>
					{#if impact.managedBy}
						<p class="text-muted-foreground">{impact.managedBy}</p>
					{/if}
				</Alert.Description>
			</Alert.Root>
		{/if}

		<div class="space-y-1 border-t pt-3">
			<p class="flex items-center gap-2 text-sm text-muted-foreground">
				<Users class="size-4 shrink-0" aria-hidden="true" />
				{m.admin_roles_userCountLabel({ count: userCount })}
			</p>
			<!-- The only rank number in the UI: the integer API consumers see on every role. -->
			<p class="text-xs text-muted-foreground">{m.admin_roles_apiRank({ rank: role.rank ?? 0 })}</p>
		</div>
	</Card.Content>
</Card.Root>

{#if showsMove}
	<RolePlacementDialog bind:open={moveOpen} role={movedRole} {roles} />
{/if}
