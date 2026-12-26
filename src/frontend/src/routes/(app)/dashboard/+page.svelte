<script lang="ts">
	import { onMount, untrack } from 'svelte';
	import { resolve } from '$app/paths';
	import { ArrowRight } from '@lucide/svelte';
	import { adminRoutes, getAdminSections, routes } from '#lib/config';
	import {
		createDashboardResources,
		getDashboardResourceKey,
		formatHomeDate,
		getDayPart,
		RecentActivity
	} from '#lib/components/dashboard';
	import * as Card from '#lib/components/ui/card';
	import * as m from '#lib/paraglide/messages';
	import type { PageData } from './$types';
	import type { WidgetResource } from '#lib/state';

	let { data }: { data: PageData } = $props();
	let user = $derived(data.user);
	let key = $derived(getDashboardResourceKey(user));
	let resources = $derived.by(() => {
		void key;
		return untrack(() => createDashboardResources(user));
	});
	let audience = $derived(getAdminSections(user).at(-1));
	let shared = $derived(audience?.pages.includes('audit') ?? false);
	$effect(() => {
		for (const page of audience?.pages ?? []) if (page !== 'audit') resources[page].ensure();
	});
	let now = $state<Date>();
	onMount(() => {
		const update = () => {
			now = new Date();
		};
		update();
		const timer = setInterval(update, 60000);
		return () => clearInterval(timer);
	});
	const greetings = {
		morning: m.home_morning,
		afternoon: m.home_afternoon,
		evening: m.home_evening
	};
	const labels = {
		jobs: m.home_jobs,
		audit: m.home_audit,
		oauthProviders: m.home_providers,
		users: m.home_users,
		roles: m.home_roles
	};
	let actions = $derived(
		audience
			? audience.pages.map((page) => ({
					label: labels[page](),
					href: adminRoutes[page].path
				}))
			: [
					{ label: m.home_edit(), href: routes.profile },
					{ label: m.home_security(), href: `${routes.settings}#security` as const },
					{ label: m.home_activity(), href: `${routes.settings}#activity` as const }
				]
	);
	let summary = $derived(
		!user.emailConfirmed
			? m.home_verify()
			: !user.twoFactorEnabled
				? m.home_secure()
				: m.home_verified()
	);
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.meta_dashboard_title() })}</title>
	<meta name="description" content={m.meta_dashboard_description()} />
</svelte:head>

{#snippet figure(
	label: string,
	value: string | number | undefined,
	resource?: WidgetResource<unknown>
)}
	<Card.Root class="row-span-2 grid min-w-0 grid-rows-subgrid gap-0 px-2 py-4 sm:p-6">
		<dt class="text-xs wrap-anywhere text-muted-foreground sm:text-sm">{label}</dt>
		<dd
			class="mt-2 text-base font-semibold tracking-tight wrap-anywhere tabular-nums sm:text-2xl lg:text-3xl"
		>
			{#if resource?.status === 'failed'}
				<button class="min-h-11 text-sm text-primary" onclick={() => resource.load()}>
					{m.error_tryAgain()}
				</button>
			{:else}
				{value ?? '—'}
			{/if}
		</dd>
	</Card.Root>
{/snippet}

<div class="max-w-[76rem]">
	<header class="mb-7 sm:mb-9">
		{#if now}
			<p class="text-sm text-muted-foreground">{formatHomeDate(now)}</p>
			<h1
				class="mt-2 mb-1 text-[1.75rem] leading-tight font-bold tracking-[-0.035em] wrap-anywhere sm:text-[2rem]"
			>
				{greetings[getDayPart(now)]()}{#if user.firstName}{m.home_name({
						name: user.firstName
					})}{/if}
			</h1>
		{:else}
			<div class="h-[4.5rem]" aria-hidden="true"></div>
		{/if}
		<p class="text-sm text-muted-foreground">
			{#if user.emailConfirmed && !user.twoFactorEnabled}<a
					class="hover:underline"
					href={resolve(`${routes.settings}#security`)}
				>
					{summary}
				</a>{:else}{summary}{/if}
		</p>
	</header>
	<dl class="mb-3 grid auto-cols-fr grid-flow-col grid-rows-[auto_auto] gap-x-2 sm:mb-4 sm:gap-x-4">
		{#if audience}
			{#each audience.pages as page (page)}
				{#if page === 'jobs'}
					{@render figure(m.home_recurring(), resources.jobs.data?.length, resources.jobs)}
					{@render figure(
						m.home_paused(),
						resources.jobs.data?.filter((job) => job.isPaused).length,
						resources.jobs
					)}
				{:else if page === 'oauthProviders'}
					{@render figure(
						m.home_active(),
						resources.oauthProviders.data?.filter((provider) => provider.isEnabled).length,
						resources.oauthProviders
					)}
				{:else if page === 'users'}
					{@render figure(m.nav_adminUsers(), resources.users.data?.totalCount, resources.users)}
				{:else if page === 'roles'}
					{@render figure(m.nav_adminRoles(), resources.roles.data?.length, resources.roles)}
				{:else if audience.pages.length === 1}
					{@render figure(
						m.nav_adminAudit(),
						resources.recentAudit.data?.totalCount,
						resources.recentAudit
					)}
				{/if}
			{/each}
		{:else}
			{@render figure(
				m.nav_profile(),
				user.firstName && user.lastName ? m.home_complete() : m.home_incomplete()
			)}
			{@render figure(m.home_signin(), user.twoFactorEnabled ? m.home_on() : m.home_off())}
			{@render figure(m.home_email(), user.emailConfirmed ? m.home_yes() : m.home_no())}
		{/if}
	</dl>
	<div class="grid gap-3 sm:gap-4 lg:grid-cols-[minmax(0,1.4fr)_minmax(0,1fr)]">
		<Card.Root class="min-w-0 px-5 pt-5 pb-2 sm:px-6 sm:pt-6">
			<RecentActivity activity={shared ? resources.recentAudit : resources.myActivity} {shared} />
		</Card.Root>
		<Card.Root class="px-5 pt-5 pb-2 sm:px-6 sm:pt-6">
			<h2 class="mb-3 font-semibold">
				{audience?.scope === 'Platform'
					? m.nav_platform()
					: audience
						? m.nav_admin()
						: m.home_account()}
			</h2>
			{#each actions as action (action.href)}
				<a
					href={resolve(action.href)}
					class="group flex min-h-13 items-center justify-between gap-2 border-t border-border/60 py-3 text-sm hover:text-primary"
				>
					{action.label}<ArrowRight
						aria-hidden="true"
						class="size-4 text-primary motion-safe:transition-transform motion-safe:group-hover:translate-x-1"
					/>
				</a>
			{/each}
		</Card.Root>
	</div>
</div>
