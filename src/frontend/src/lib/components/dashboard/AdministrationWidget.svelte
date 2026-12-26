<script lang="ts">
	import { resolve } from '$app/paths';
	import { adminRoutes } from '#lib/config';
	import { ChevronRight, ShieldCheck, Users } from '@lucide/svelte';
	import { hasPermission } from '#lib/utils/permissions.ts';
	import { getLocale } from '#lib/paraglide/runtime';
	import * as m from '#lib/paraglide/messages';
	import type { WidgetResource } from '#lib/state';
	import DashboardWidget from './DashboardWidget.svelte';
	import type { DashboardWidgetProps } from './widgets';

	let { user, resources }: DashboardWidgetProps = $props();

	let canUsers = $derived(hasPermission(user, adminRoutes.users.permission));
	let canRoles = $derived(hasPermission(user, adminRoutes.roles.permission));

	$effect(() => {
		if (canUsers) resources.users.ensure();
		if (canRoles) resources.roles.ensure();
	});

	/** The three roles with the most users, so the busiest roles are one click away. */
	let busiestRoles = $derived(
		[...(resources.roles.data ?? [])].sort((a, b) => b.userCount - a.userCount).slice(0, 3)
	);

	/** The figure next to a task, or nothing while it loads or when it failed. */
	function countOf<T>(resource: WidgetResource<T>, read: (data: T) => number): string | null {
		return resource.data === null ? null : read(resource.data).toLocaleString(getLocale());
	}

	let userCount = $derived(countOf(resources.users, (data) => data.totalCount));
	let roleCount = $derived(countOf(resources.roles, (data) => data.length));
	let failed = $derived(
		(canUsers && resources.users.status === 'failed') ||
			(canRoles && resources.roles.status === 'failed')
	);

	function retry() {
		if (resources.users.status === 'failed') void resources.users.load();
		if (resources.roles.status === 'failed') void resources.roles.load();
	}
</script>

{#snippet task(href: string, Icon: typeof Users, label: string, hint: string, count: string | null)}
	<!-- eslint-disable svelte/no-navigation-without-resolve -- href is pre-resolved -->
	<a
		{href}
		class="group -mx-2 flex min-h-14 items-center gap-3 rounded-lg px-2 py-2 hover:bg-muted/40 focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
	>
		<span
			class="flex size-9 shrink-0 items-center justify-center rounded-lg bg-primary/10 text-primary"
		>
			<Icon aria-hidden="true" class="size-4" />
		</span>
		<span class="min-w-0 flex-1">
			<span class="block truncate text-sm font-medium">{label}</span>
			<span class="block truncate text-xs text-muted-foreground">{hint}</span>
		</span>
		{#if count !== null}
			<span class="shrink-0 text-sm font-medium tabular-nums">{count}</span>
		{/if}
		<ChevronRight
			aria-hidden="true"
			class="size-4 shrink-0 text-muted-foreground transition-transform group-hover:translate-x-0.5 rtl:rotate-180"
		/>
	</a>
	<!-- eslint-enable svelte/no-navigation-without-resolve -->
{/snippet}

<DashboardWidget title={m.dashboard_admin_title()}>
	<div class="flex flex-1 flex-col gap-1">
		{#if canUsers}
			{@render task(
				resolve(adminRoutes.users.path),
				Users,
				m.dashboard_admin_users(),
				m.dashboard_admin_usersHint(),
				userCount
			)}
		{/if}
		{#if canRoles}
			{@render task(
				resolve(adminRoutes.roles.path),
				ShieldCheck,
				m.dashboard_admin_roles(),
				m.dashboard_admin_rolesHint(),
				roleCount
			)}
		{/if}
	</div>

	{#if busiestRoles.length > 0}
		<div class="mt-3 border-t pt-3">
			<p class="mb-1 text-xs text-muted-foreground">{m.dashboard_admin_busiestRoles()}</p>
			<ul>
				{#each busiestRoles as role (role.id)}
					<li>
						<!-- eslint-disable svelte/no-navigation-without-resolve -- href is pre-resolved -->
						<a
							href={resolve(`admin/roles/${role.id}`)}
							class="-mx-2 flex min-h-11 items-center justify-between gap-3 rounded-md px-2 text-sm hover:bg-muted/40 focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
						>
							<span class="min-w-0 truncate">{role.name}</span>
							<span class="shrink-0 text-xs text-muted-foreground tabular-nums">
								{m.admin_roles_userCountLabel({ count: role.userCount })}
							</span>
						</a>
						<!-- eslint-enable svelte/no-navigation-without-resolve -->
					</li>
				{/each}
			</ul>
		</div>
	{/if}

	{#if failed}
		<div class="mt-3 flex flex-wrap items-center gap-x-2 border-t pt-3" role="alert">
			<span class="text-xs text-muted-foreground">{m.dashboard_admin_countsFailed()}</span>
			<button
				type="button"
				class="inline-flex min-h-11 items-center text-xs text-primary hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
				onclick={retry}
			>
				{m.dashboard_widget_retry()}
			</button>
		</div>
	{/if}
</DashboardWidget>
