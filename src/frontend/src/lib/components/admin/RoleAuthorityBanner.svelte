<script lang="ts">
	import { CircleCheck, Eye, Lock, MapPin } from '@lucide/svelte';
	import type { AdminRole, CallerRoleAuthority } from '$lib/types';
	import { getLocale } from '$lib/paraglide/runtime';
	import * as m from '$lib/paraglide/messages';

	interface Props {
		authority: CallerRoleAuthority;
		roles: AdminRole[];
		/** Whether the roles below can be dragged (a mouse, and a role with Move): says so. */
		offersDrag?: boolean;
	}

	let { authority, roles, offersDrag = false }: Props = $props();

	let roleNames = $derived(
		(authority.highestRoles ?? []).map((role) => role.name ?? '').filter(Boolean)
	);
	let title = $derived(
		roleNames.length > 0
			? m.admin_roles_signedInAs({
					roles: new Intl.ListFormat(getLocale(), { type: 'conjunction' }).format(roleNames)
				})
			: m.admin_roles_signedInNoRoles()
	);
	// The server's canManage flags, not a rank comparison: a role below the caller that grants a
	// permission the caller lacks is not counted.
	let manageCount = $derived(roles.filter((role) => role.canManage).length);
	// With no role the caller can change, "You can change 0 roles" says nothing: the line is left out.
	// On a mouse, with a role to drag, the line adds that roles can be dragged as well as moved.
	let summary = $derived(
		!authority.canManageRoles
			? m.admin_roles_viewOnlyBanner()
			: manageCount > 0
				? [
						m.admin_roles_manageCount({ count: manageCount }),
						offersDrag && m.admin_roles_dragBannerHint()
					]
						.filter(Boolean)
						.join(' ')
				: undefined
	);
</script>

<div
	class="flex flex-col gap-4 rounded-xl border bg-card p-4 text-card-foreground shadow-sm lg:flex-row lg:items-center lg:justify-between"
>
	<div class="flex min-w-0 items-start gap-3">
		<span
			class="flex size-10 shrink-0 items-center justify-center rounded-lg bg-primary text-primary-foreground"
			aria-hidden="true"
		>
			<MapPin class="size-5" />
		</span>
		<div class="min-w-0">
			<p class="font-semibold break-words">{title}</p>
			{#if summary}
				<p class="text-sm break-words text-muted-foreground">{summary}</p>
			{/if}
		</div>
	</div>
	<ul class="flex flex-wrap items-center gap-x-4 gap-y-2 text-sm">
		{#if authority.canManageRoles}
			<li class="flex items-center gap-1.5">
				<CircleCheck class="size-5 text-success dark:text-success-foreground" aria-hidden="true" />
				{m.admin_roles_canManage()}
			</li>
		{:else}
			<li class="flex items-center gap-1.5">
				<span
					class="flex size-5 items-center justify-center rounded-full border bg-background text-muted-foreground"
					aria-hidden="true"
				>
					<Eye class="size-3" />
				</span>
				{m.admin_roles_viewOnly()}
			</li>
		{/if}
		<li class="flex items-center gap-1.5">
			<span
				class="flex size-5 items-center justify-center rounded-full border bg-background text-muted-foreground"
				aria-hidden="true"
			>
				<Lock class="size-3" />
			</span>
			{m.admin_roles_locked()}
		</li>
		<li class="flex items-center gap-1.5">
			<span
				class="flex size-5 items-center justify-center rounded-full bg-primary text-primary-foreground"
				aria-hidden="true"
			>
				<MapPin class="size-3" />
			</span>
			{m.admin_roles_legendYourLevel()}
		</li>
	</ul>
</div>
