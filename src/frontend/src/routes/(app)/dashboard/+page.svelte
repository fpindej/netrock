<script lang="ts">
	import { destinationLabels, WorkspaceOffer } from '#lib/components/workspaces';
	import { Button } from '#lib/components/ui/button';
	import { refreshAll } from '$app/navigation';
	import { CreateUserDialog } from '#lib/components/admin';
	import { hasPermission, Permissions } from '#lib/utils/permissions.ts';

	import { jobLabel } from '#lib/utils/jobs.ts';
	import { onMount, untrack } from 'svelte';
	import { resolve } from '$app/paths';
	import { WorkspaceGrid } from '#lib/components/common';
	import {
		shortcutsState,
		getShortcutSymbol,
		ShortcutAction
	} from '#lib/state/shortcuts.svelte.ts';
	import { adminPageNav } from '#lib/components/layout';
	import { ArrowRight, Search, UserPlus, UserRound, Shield, History, Clock } from '@lucide/svelte';
	import { adminRoutes, getAdminSections, routes, type AdminRouteKey } from '#lib/config';
	import {
		createDashboardResources,
		getDashboardResourceKey,
		formatHomeDate,
		getDayPart,
		jobFailures,
		upcomingJobs,
		formatNextRun,
		RecentUsers,
		RecentActivity
	} from '#lib/components/dashboard';
	import * as Card from '#lib/components/ui/card';
	import * as m from '#lib/paraglide/messages';
	import type { PageData } from './$types';
	import type { WidgetResource } from '#lib/state';

	let { data }: { data: PageData } = $props();
	const offerReferences = $derived(
		destinationLabels([
			...(data.invitations ?? []).map(({ tenantId, workspaceName }) => ({
				tenantId,
				name: workspaceName
			})),
			...(data.ownerOffers ?? []).map(({ tenantId, name }) => ({ tenantId, name }))
		])
	);
	let user = $derived(data.user);
	let key = $derived(getDashboardResourceKey(user));
	let resources = $derived.by(() => {
		void key;
		return untrack(() => createDashboardResources(user));
	});
	// These platform tools have no Home widget.
	type HomePage = Exclude<AdminRouteKey, 'assistant' | 'workspaces'>;
	const isHomePage = (page: AdminRouteKey): page is HomePage =>
		page !== 'assistant' && page !== 'workspaces';
	let audience = $derived(
		getAdminSections(user)
			.map((section) => ({ group: section.group, pages: section.pages.filter(isHomePage) }))
			.filter((section) => section.pages.length > 0)
			.at(-1)
	);
	let shared = $derived(audience?.pages.includes('audit') ?? false);
	let showUsers = $derived(audience?.pages.includes('users') ?? false);
	let canInvite = $derived(showUsers && hasPermission(user, Permissions.Users.Manage));
	let inviteOpen = $state(false);
	$effect(() => {
		if (!audience) resources.sessions.ensure();
		if (showUsers) resources.invitations.ensure();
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
	let hasJobs = $derived(audience?.pages.includes('jobs') ?? false);
	let failures = $derived(resources.jobs.data && jobFailures(resources.jobs.data));
	let failureCount = $derived(
		failures?.incomplete
			? failures.count
				? `${failures.count}+`
				: m.admin_jobs_outcome_unknown()
			: failures?.count
	);
	let upcoming = $derived(now ? upcomingJobs(resources.jobs.data ?? [], now) : []);
	const hints = {
		jobs: m.home_jobHint,
		audit: m.home_auditHint,
		oauthProviders: m.home_providerHint,
		users: m.home_usersHint,
		roles: m.home_rolesHint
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
					label:
						page === 'jobs' && failures?.count
							? m.home_reviewFailed({ count: failures.count })
							: labels[page](),
					icon: adminPageNav[page].icon,
					hint: hints[page](),
					href: page === 'jobs' && failures?.count ? failures.path : adminRoutes[page].path
				}))
			: [
					{
						label: m.home_edit(),
						icon: UserRound,
						hint: m.home_profileHint(),
						href: routes.profile
					},
					{
						label: m.home_security(),
						icon: Shield,
						hint: m.home_securityHint(),
						href: `${routes.settings}#security` as const
					},
					{
						label: m.home_activity(),
						icon: History,
						hint: m.home_activityHint(),
						href: `${routes.settings}#activity` as const
					}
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
	resource?: WidgetResource<unknown>,
	variant?: 'failure' | 'invitations'
)}
	<Card.Root class="relative row-span-2 grid min-w-0 grid-rows-subgrid gap-0 px-2 py-4 sm:p-6">
		<dt class="text-xs wrap-anywhere text-muted-foreground sm:text-sm">
			{#if variant === 'invitations' && typeof value === 'number'}
				<a
					class="-my-3 inline-flex min-h-11 items-center gap-1 text-primary after:absolute after:inset-0 hover:underline"
					href={resolve('admin/users?pending=true')}
					aria-label={label + ', ' + m.home_pending({ count: value })}
				>
					{label}
					<ArrowRight class="size-3 shrink-0" aria-hidden="true" />
				</a>
			{:else}{label}{/if}
		</dt>
		<dd
			class="mt-2 text-base font-semibold tracking-tight wrap-anywhere tabular-nums sm:text-2xl lg:text-3xl"
		>
			{#if resource?.status === 'failed'}
				<button class="min-h-11 text-sm text-primary" onclick={() => resource.load()}>
					{m.error_tryAgain()}
				</button>
			{:else if variant === 'failure'}
				<span class="text-destructive">{value}</span>
			{:else}
				{#if value === undefined}<span class="sr-only">{m.nav_loadingPage()}</span><span
						class="pending-indicator inline-block h-4 w-10 rounded bg-muted"
						aria-hidden="true"
					></span>{:else}{value}{/if}
			{/if}
		</dd>
	</Card.Root>
{/snippet}

<WorkspaceGrid alignPanels>
	{#snippet header()}
		<header class="flex flex-wrap items-center justify-between gap-3">
			<div class="min-w-0">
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
					<h1
						class="flex h-[4.5rem] items-end text-[1.75rem] font-bold tracking-tight sm:text-[2rem]"
					>
						{m.nav_dashboard()}
					</h1>
				{/if}
				<p class="text-sm text-muted-foreground">
					{#if user.emailConfirmed && !user.twoFactorEnabled}<a
							class="text-primary hover:underline"
							href={resolve(`${routes.settings}#security`)}
						>
							{summary}
						</a>{:else}{summary}{/if}
				</p>
			</div>
			<div class="flex flex-wrap gap-2">
				<button
					class="hidden min-h-11 shrink-0 items-center gap-3 rounded-full border bg-card px-4 text-sm text-muted-foreground shadow-card hover:border-primary md:flex"
					onclick={() => (shortcutsState.isCommandPaletteOpen = true)}
				>
					<Search class="size-4 text-primary" />{m.home_search()}<kbd
						class="rounded-md bg-muted px-1.5 py-1 text-xs"
					>
						{getShortcutSymbol(ShortcutAction.CommandPalette)}
					</kbd>
				</button>
			</div>
		</header>
		{#if data.ownerOffers === null || data.invitations === null}
			<p role="alert" class="text-sm">
				{m.workspace_offer_failed()}
				<Button variant="link" onclick={() => refreshAll()}>{m.workspace_reload()}</Button>
			</p>
		{/if}
		{#if data.ownerOffers?.length || data.invitations?.length}
			<Card.Root>
				<Card.Header><Card.Title>{m.workspace_offer_title()}</Card.Title></Card.Header>
				<Card.Content>
					<ul class="divide-y">
						{#each data.invitations ?? [] as invitation (invitation.id)}
							<WorkspaceOffer {invitation} reference={offerReferences.get(invitation.tenantId)} />
						{/each}
						{#each data.ownerOffers ?? [] as offer (offer.id)}
							<WorkspaceOffer {offer} reference={offerReferences.get(offer.tenantId)} />
						{/each}
					</ul>
				</Card.Content>
			</Card.Root>
		{/if}
		<dl class="grid auto-cols-fr grid-flow-col grid-rows-[auto_auto] gap-x-2 sm:gap-x-5">
			{#if audience}
				{#each audience.pages as page (page)}
					{#if page === 'jobs'}
						{@render figure(m.home_recurring(), resources.jobs.data?.length, resources.jobs)}
						{@render figure(
							m.admin_jobs_failingFilter(),
							failureCount,
							resources.jobs,
							failures?.count ? 'failure' : undefined
						)}
					{:else if page === 'oauthProviders'}
						{@render figure(
							m.home_active(),
							resources.oauthProviders.data?.filter((provider) => provider.isEnabled).length,
							resources.oauthProviders
						)}
					{:else if page === 'users'}
						{#if resources.users.status !== 'unavailable'}
							{@render figure(
								m.nav_adminUsers(),
								resources.users.data?.totalCount,
								resources.users
							)}
						{/if}
						{#if resources.invitations.status !== 'unavailable'}
							{@render figure(
								m.home_invitations(),
								resources.invitations.data?.totalCount,
								resources.invitations,
								'invitations'
							)}
						{/if}
					{:else if page === 'roles'}
						{@render figure(m.nav_adminRoles(), resources.roles.data?.length, resources.roles)}
					{:else if !hasJobs}
						{@render figure(
							m.home_events(),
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
				{#if resources.sessions.status !== 'unavailable'}
					{@render figure(
						m.home_sessions(),
						resources.sessions.data?.activeCount,
						resources.sessions
					)}
				{/if}
			{/if}
		</dl>
	{/snippet}
	{#snippet primary()}
		<Card.Root class="min-w-0 px-5 pt-5 pb-2 sm:px-6 sm:pt-6">
			{#if showUsers && resources.users.status !== 'unavailable'}
				<RecentUsers users={resources.users} />
			{:else}
				<RecentActivity
					activity={shared ? resources.recentAudit : resources.myActivity}
					{shared}
					userId={user.id}
				/>
			{/if}
			{#if upcoming.length && now}
				<h2 class="mt-5 mb-3 font-semibold">{m.home_upcoming()}</h2>
				{#each upcoming as job (job.id)}
					<a
						href={resolve(`admin/jobs/${job.id}`)}
						class="flex min-h-14 items-center gap-3 border-t border-border/60 py-3 text-sm hover:text-primary"
					>
						<Clock class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
						<span class="min-w-0 flex-1 wrap-anywhere" title={job.id}>{jobLabel(job.id)}</span>
						<time
							class="shrink-0 text-xs text-muted-foreground tabular-nums"
							datetime={job.nextExecution}
						>
							{formatNextRun(job.nextExecution, now)}
						</time>
					</a>
				{/each}
			{/if}
		</Card.Root>
	{/snippet}
	{#snippet secondary()}
		<Card.Root class="flex flex-col px-5 pt-5 pb-2 sm:px-6 sm:pt-6">
			<h2 class="mb-3 font-semibold">
				{audience?.group === 'Platform'
					? m.nav_platform()
					: audience
						? m.nav_admin()
						: m.home_account()}
			</h2>
			{#each actions as action (action.href)}
				<a
					href={resolve(action.href)}
					class="group flex min-h-16 flex-1 items-center gap-3 border-t border-border/60 py-4 text-sm hover:text-primary"
				>
					<span class="grid size-9 shrink-0 place-items-center rounded-xl bg-muted text-primary">
						<action.icon class="size-4" aria-hidden="true" />
					</span>
					<span class="min-w-0 flex-1 font-medium">
						{action.label}<span class="mt-1 block text-xs font-normal text-muted-foreground">
							{action.hint}
						</span>
					</span><ArrowRight
						aria-hidden="true"
						class="size-4 text-primary motion-safe:transition-transform motion-safe:group-hover:translate-x-1"
					/>
				</a>
				{#if action.href === adminRoutes.users.path && canInvite}
					<button
						class="group flex min-h-16 flex-1 items-center gap-3 border-t border-border/60 py-4 text-start text-sm hover:text-primary"
						onclick={() => (inviteOpen = true)}
					>
						<span class="grid size-9 shrink-0 place-items-center rounded-xl bg-muted text-primary">
							<UserPlus class="size-4" aria-hidden="true" />
						</span>
						<span class="min-w-0 flex-1 font-medium">
							{m.home_invite()}<span class="mt-1 block text-xs font-normal text-muted-foreground">
								{m.home_inviteHint()}
							</span>
						</span>
						<ArrowRight
							class="size-4 text-primary motion-safe:transition-transform motion-safe:group-hover:translate-x-1"
							aria-hidden="true"
						/>
					</button>
				{/if}
			{/each}
		</Card.Root>
	{/snippet}
</WorkspaceGrid>
{#if canInvite}
	<CreateUserDialog
		bind:open={inviteOpen}
		userId={user.id}
		onCreated={() => {
			void resources.users.load();
			void resources.invitations.load();
		}}
	/>
{/if}
