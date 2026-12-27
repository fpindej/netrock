<script lang="ts">
	import { destinationLabels } from '#lib/components/workspaces';
	import { AssistantHost } from '#lib/components/assistant';
	import * as Sidebar from '#lib/components/ui/sidebar';
	import { AppSidebar, Header, ContentHeader, CommandPalette } from '#lib/components/layout';
	import { EmailVerificationBanner } from '#lib/components/auth';
	import { page } from '$app/state';
	import { refreshAll } from '$app/navigation';
	import { healthState } from '#lib/state';
	import { purgeFormEdits } from '#lib/utils';
	import { MAIN_CONTENT_ID } from '#lib/utils/navigation-focus.ts';

	let { children, data } = $props();

	let workspaceLabel = $derived.by(() => {
		const id = page.params.tenantId;
		if (!id) return;
		const destinations = data.destinations ?? [];
		const current = destinations.find((w) => w.tenantId === id);
		if (!current) return id;
		const suffix = destinationLabels(destinations).get(id);
		return suffix ? current.name + ' · ' + suffix : current.name;
	});
	// Another account may have signed in on this tab without a sign-out in between.
	$effect(() => purgeFormEdits(data.user.id));

	// When health polling detects the backend went down, re-run server loads.
	// The (app) layout.server.ts will throw 503, showing the error page with
	// auto-recovery. Only trigger on a confirmed online->offline transition.
	let wasOnline = false;
	$effect(() => {
		if (healthState.checked && wasOnline && !healthState.online) {
			refreshAll();
		}
		if (healthState.checked) wasOnline = healthState.online;
	});

	// A browser can restore a full document after logout or revocation in another tab.
	// Keep the cached shell hidden until a new GET has revalidated this account and URL.
	function hideCachedShell(event: PageTransitionEvent) {
		if (event.persisted) document.documentElement.hidden = true;
	}

	function restoreShell(event: PageTransitionEvent) {
		if (event.persisted) window.location.replace(window.location.href);
	}
</script>

<svelte:window onpagehide={hideCachedShell} onpageshow={restoreShell} />

{#key data.user.id + (page.params.tenantId ?? '')}
	<AssistantHost
		user={data.user}
		available={data.assistantAvailable}
		status={data.assistantStatus}
		tenantId={page.params.tenantId}
		{workspaceLabel}
	>
		{#snippet shell(panel)}
			<CommandPalette user={data.user} />

			<Sidebar.Provider open={data.sidebarOpen} class="h-dvh overflow-hidden">
				<AppSidebar user={data.user} destinations={data.destinations} />
				<Sidebar.Inset class="min-w-0">
					<Header user={data.user} />
					{#if !data.user.emailConfirmed}
						<EmailVerificationBanner />
					{/if}
					<!-- No desktop title bar: each page opens with its own PageHeader, and detail pages get a
		     breadcrumb trail above it. The canvas is full width, left-aligned up to a very wide cap, so tables and
		     operational views use the room; form pages keep their own reading width. -->
					<div
						id={MAIN_CONTENT_ID}
						tabindex="-1"
						class="flex min-h-0 flex-1 flex-col {page.route.id === '/(app)/assistant' ||
						page.route.id === '/(app)/t/[tenantId]/assistant'
							? 'overflow-hidden p-2 pb-[max(0.5rem,env(safe-area-inset-bottom,0px))] sm:p-4 lg:p-9'
							: 'overflow-y-auto overscroll-contain px-4 pt-5 pb-[max(4rem,calc(env(safe-area-inset-bottom,0px)+2rem))] sm:px-6 sm:pt-6 lg:px-9 lg:pt-9 2xl:px-12 2xl:pt-12'}"
					>
						{#if !page.params.tenantId}<ContentHeader />{/if}
						{#key page.url.pathname}
							<div
								class="mx-auto w-full max-w-[160rem] motion-safe:duration-300 motion-safe:animate-in motion-safe:fade-in motion-safe:slide-in-from-bottom-2"
							>
								{@render children()}
							</div>
						{/key}
						{@render panel()}
					</div>
				</Sidebar.Inset>
			</Sidebar.Provider>
		{/snippet}
	</AssistantHost>
{/key}
