<script lang="ts">
	import { Badge } from '$lib/components/ui/badge';
	import { Button } from '$lib/components/ui/button';
	import {
		Anchor,
		ArrowUpDown,
		ChevronRight,
		CircleCheck,
		Eye,
		KeyRound,
		Lock,
		MapPin,
		Users
	} from '@lucide/svelte';
	import { resolve } from '$app/paths';
	import type { AdminRole } from '$lib/types';
	import {
		canMoveRole,
		cn,
		getRoleStatus,
		getRoleStatusLabel,
		getRoleStatusText,
		groupPermissions,
		isCallerRankRole,
		isPlatformScope,
		showsFixedLevelHint
	} from '$lib/utils';
	import * as m from '$lib/paraglide/messages';

	interface Props {
		role: AdminRole;
		/**
		 * The rank whose held roles get the "You" badge (see `getCallerPinRank`). Other held roles
		 * keep the "You hold this role" badge.
		 */
		pinRank?: number;
		/** Opens the Move dialog. The Move button shows only with it, on a role that can move. */
		onMove?: (role: AdminRole) => void;
	}

	let { role, pinRank, onMove }: Props = $props();

	let pinned = $derived(isCallerRankRole(role, pinRank));
	let movable = $derived(onMove !== undefined && canMoveRole(role));
	let fixedLevel = $derived(showsFixedLevelHint(role));

	let status = $derived(getRoleStatus(role));
	let statusText = $derived(getRoleStatusText(status));
	let reason = $derived(getRoleStatusLabel(role));
	let groups = $derived(groupPermissions(role.permissions ?? []));
	let linkName = $derived.by(() => {
		const name = role.name ?? '';
		const fullStatus = reason ? `${statusText}, ${reason}` : statusText;
		return role.canManage
			? m.admin_roles_openRoleNamed({ name, status: fullStatus })
			: m.admin_roles_viewRoleNamed({ name, status: fullStatus });
	});
</script>

<!-- The whole card opens the role through the stretched link in its footer; the Move button sits
     above that link. The two-column layout follows the card's own width, not the viewport, so a
     sidebar, the rules panel or a tied role beside it never squeezes the text column. -->
<div class="@container">
	<div
		class={cn(
			'relative grid gap-x-4 gap-y-2 rounded-xl border bg-card p-4 text-card-foreground shadow-sm transition-colors hover:border-foreground/25 @xl:grid-cols-[minmax(0,1fr)_auto]',
			!role.canManage && 'border-dashed bg-muted/40 shadow-none'
		)}
	>
		<div class="flex min-w-0 flex-wrap items-center gap-2 @xl:col-start-1 @xl:row-start-1">
			<span class="font-semibold break-words">{role.name}</span>
			<Badge variant="outline" class="shrink-0 font-medium">
				{role.isSystem ? m.admin_roles_system() : m.admin_roles_custom()}
			</Badge>
			{#if isPlatformScope(role.scope)}
				<Badge variant="outline" class="shrink-0 font-medium">{m.admin_roles_platform()}</Badge>
			{/if}
			{#if role.heldByCaller}
				<Badge class="shrink-0 gap-1">
					<MapPin class="size-3" aria-hidden="true" />
					{#if pinned}
						{m.admin_roles_you()}<span class="sr-only">: {m.admin_roles_youHoldThis()}</span>
					{:else}
						{m.admin_roles_youHoldThis()}
					{/if}
				</Badge>
			{/if}
		</div>

		{#if role.description || fixedLevel}
			<div class="min-w-0 space-y-1 @xl:col-start-1 @xl:row-start-2">
				{#if role.description}
					<p class="text-sm break-words text-muted-foreground">{role.description}</p>
				{/if}
				{#if fixedLevel}
					<p class="flex items-center gap-1.5 text-xs text-muted-foreground">
						<Anchor class="size-3.5 shrink-0" aria-hidden="true" />
						{m.admin_roles_fixedLevel()}
					</p>
				{/if}
			</div>
		{/if}

		<div
			class="flex flex-col items-start gap-1 @xl:col-start-2 @xl:row-span-2 @xl:row-start-1 @xl:max-w-60 @xl:items-end @xl:justify-self-end"
		>
			<Badge
				variant={status === 'canManage'
					? 'successSoft'
					: status === 'viewOnly'
						? 'secondary'
						: 'outline'}
				class="shrink-0 gap-1"
			>
				{#if status === 'canManage'}
					<CircleCheck class="size-3.5" aria-hidden="true" />
				{:else if status === 'viewOnly'}
					<Eye class="size-3.5" aria-hidden="true" />
				{:else}
					<Lock class="size-3.5" aria-hidden="true" />
				{/if}
				{statusText}
			</Badge>
			{#if reason}
				<p class="text-xs break-words text-muted-foreground @xl:text-end">{reason}</p>
			{/if}
		</div>

		<div
			class="flex min-w-0 flex-wrap items-center gap-x-4 gap-y-1 text-sm @xl:col-start-1 @xl:row-start-3"
		>
			{#if groups.length > 0}
				{#each groups as group (group.category)}
					<p class="min-w-0 break-words">
						<span class="font-semibold capitalize">{group.category}</span>
						<span class="text-muted-foreground">{group.actions.join(', ')}</span>
					</p>
				{/each}
			{:else}
				<p class="flex items-center gap-1.5 text-muted-foreground">
					<KeyRound class="size-3.5 shrink-0" aria-hidden="true" />
					{role.grantsAllPermissions
						? m.admin_roles_implicitFullAccess()
						: m.admin_roles_noPermissions()}
				</p>
			{/if}
		</div>

		<!-- On a narrow card the user count takes its own row and the actions stay together on the
		     next, so every card wraps the same way whatever its name or count. -->
		<div
			class="flex flex-wrap items-center gap-x-4 gap-y-1 @xl:col-start-2 @xl:row-start-3 @xl:justify-end"
		>
			<span class="flex w-full items-center gap-1 text-xs text-muted-foreground @sm:w-auto">
				<Users class="size-3.5 shrink-0" aria-hidden="true" />
				{m.admin_roles_userCountLabel({ count: role.userCount ?? 0 })}
			</span>
			<div class="flex flex-wrap items-center gap-x-4 gap-y-1">
				{#if movable}
					<Button
						variant="outline"
						class="relative z-10 min-h-11 gap-1.5"
						aria-label={m.admin_roles_moveRoleNamed({ name: role.name ?? '' })}
						onclick={() => onMove?.(role)}
					>
						<ArrowUpDown class="size-4" aria-hidden="true" />
						{m.admin_roles_move()}
					</Button>
				{/if}
				<!-- eslint-disable svelte/no-navigation-without-resolve -- href is pre-resolved -->
				<a
					href={resolve(`/admin/roles/${role.id}`)}
					aria-label={linkName}
					class="inline-flex min-h-11 items-center gap-1 text-sm font-semibold after:absolute after:inset-0 after:rounded-xl after:content-[''] focus-visible:outline-none focus-visible:after:ring-2 focus-visible:after:ring-ring"
				>
					{role.canManage ? m.admin_roles_openRole() : m.admin_roles_viewRole()}
					<ChevronRight class="size-4 rtl:rotate-180" aria-hidden="true" />
				</a>
				<!-- eslint-enable svelte/no-navigation-without-resolve -->
			</div>
		</div>
	</div>
</div>
