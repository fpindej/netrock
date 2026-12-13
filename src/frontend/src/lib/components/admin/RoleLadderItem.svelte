<script lang="ts">
	import { Badge } from '$lib/components/ui/badge';
	import { ChevronRight, CircleCheck, Eye, KeyRound, Lock, MapPin, Users } from '@lucide/svelte';
	import { resolve } from '$app/paths';
	import type { AdminRole } from '$lib/types';
	import {
		cn,
		getRoleStatus,
		getRoleStatusLabel,
		getRoleStatusText,
		groupPermissions,
		isCallerRankRole,
		isPlatformScope
	} from '$lib/utils';
	import * as m from '$lib/paraglide/messages';
	import RoleLadderRow from './RoleLadderRow.svelte';

	interface Props {
		role: AdminRole;
		/**
		 * The rank whose held roles get the "Your rank" pin on the rail (see `getCallerPinRank`).
		 * Other held roles keep the "You hold this role" badge but show their status node.
		 */
		pinRank?: number;
	}

	let { role, pinRank }: Props = $props();

	let pinned = $derived(isCallerRankRole(role, pinRank));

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

<RoleLadderRow>
	{#snippet rank()}
		<span class="text-base leading-6 font-semibold break-all tabular-nums sm:text-2xl">
			<span class="sr-only">{m.admin_roles_rank()}</span>
			{role.rank ?? 0}
		</span>
	{/snippet}
	{#snippet node()}
		{#if pinned}
			<span
				class="flex size-6 items-center justify-center rounded-full bg-primary text-primary-foreground ring-4 ring-background"
			>
				<MapPin class="size-3.5" />
			</span>
		{:else if status === 'canManage'}
			<span
				class="flex size-6 items-center justify-center rounded-full bg-background text-success dark:text-success-foreground"
			>
				<CircleCheck class="size-5" />
			</span>
		{:else}
			<span
				class="flex size-6 items-center justify-center rounded-full border bg-background text-muted-foreground"
			>
				{#if status === 'viewOnly'}
					<Eye class="size-3.5" />
				{:else}
					<Lock class="size-3.5" />
				{/if}
			</span>
		{/if}
	{/snippet}

	<!-- The whole card opens the role through the stretched link in its footer. The two-column
	     layout follows the card's own width, not the viewport, so a sidebar or the rules panel
	     beside the ladder never squeezes the text column. -->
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
						{m.admin_roles_youHoldThis()}
					</Badge>
				{/if}
			</div>

			{#if role.description}
				<p class="text-sm break-words text-muted-foreground @xl:col-start-1 @xl:row-start-2">
					{role.description}
				</p>
			{/if}

			<div
				class="flex flex-col items-start gap-1 @xl:col-start-2 @xl:row-span-2 @xl:row-start-1 @xl:max-w-60 @xl:items-end"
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

			<div
				class="flex flex-wrap items-center gap-x-4 @xl:col-start-2 @xl:row-start-3 @xl:justify-end"
			>
				<span class="flex items-center gap-1 text-xs text-muted-foreground">
					<Users class="size-3.5 shrink-0" aria-hidden="true" />
					{m.admin_roles_userCountLabel({ count: role.userCount ?? 0 })}
				</span>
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
</RoleLadderRow>
