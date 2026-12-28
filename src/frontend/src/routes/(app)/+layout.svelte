<script lang="ts">
	import { tick, untrack } from 'svelte';
	import {
		checkWorkspaceSelection,
		readWorkspaceSelection,
		rememberWorkspaceSelection,
		clearWorkspaceSelection
	} from '#lib/utils/workspace-navigation.ts';
	import { Button } from '#lib/components/ui/button';
	import type { WorkspaceAccess } from '#lib/types';
	import * as m from '#lib/paraglide/messages';
	import { destinationLabels } from '#lib/components/workspaces';
	import { AssistantHost } from '#lib/components/assistant';
	import * as Sidebar from '#lib/components/ui/sidebar';
	import {
		AppSidebar,
		Header,
		ContentHeader,
		CommandPalette,
		watchWorkspace
	} from '#lib/components/layout';
	import { EmailVerificationBanner } from '#lib/components/auth';
	import { page } from '$app/state';
	import { refreshAll } from '$app/navigation';
	import { shortcutsState } from '#lib/state/shortcuts.svelte.ts';
	import { healthState } from '#lib/state';
	import { purgeFormEdits } from '#lib/utils';
	import { focusPage, MAIN_CONTENT_ID } from '#lib/utils/navigation-focus.ts';

	let { children, data } = $props();

	// Page authority is newer than the directory and disappears on a failed load.
	let snapshot = $derived(
		!page.error && page.data.workspace?.tenantId === page.params.tenantId
			? page.data.workspace
			: undefined
	);
	let invalidated = $state.raw<WorkspaceAccess>();
	let unavailable = $derived(!!snapshot && snapshot === invalidated);
	let workspace = $derived(unavailable ? undefined : snapshot);
	// A tab preference can supply navigation only. Only the assistant host can
	// carry a live, explicitly opened chat across account pages.
	// Kit replaces params and layout data during global navigation. Derive primitive
	// identities first so equivalent responses cannot tear down an active check.
	const accountId = $derived(data.user.id);
	const routeTenant = $derived(page.params.tenantId);
	const directory = $derived(JSON.stringify(data.destinations));
	const scope = $derived({ userId: accountId, tenantId: routeTenant, directory });
	let checked = $state.raw<{ scope: typeof scope; access?: WorkspaceAccess; excluded?: string }>();
	const remembered = $derived(
		!page.params.tenantId && checked?.scope === scope ? checked : undefined
	);
	const singleMode = $derived(
		data.destinations?.length === 1 && data.destinations[0]?.isSingleWorkspace === true
	);
	const single = $derived(
		!routeTenant && data.singleWorkspace !== invalidated ? data.singleWorkspace : undefined
	);
	const navigation = $derived(workspace ?? single ?? remembered?.access);

	// Consume the outgoing page once, before the next paint. This is presentation only:
	// a cold load, different account, missing destination or changed enrollment starts empty.
	let outgoing: { userId: string; access: WorkspaceAccess } | undefined;
	$effect.pre(() => {
		const current = scope;
		const previous = outgoing;
		outgoing = undefined;
		if (current.tenantId) {
			checked = undefined;
			if (workspace) {
				rememberWorkspaceSelection(current.userId, workspace);
				outgoing = { userId: current.userId, access: workspace };
			} else if (
				!unavailable &&
				([401, 403, 404].includes(page.status) ||
					readWorkspaceSelection(current.userId)?.tenantId !== current.tenantId)
			)
				clearWorkspaceSelection();
			return;
		}

		if (singleMode) {
			checked = undefined;
			return;
		}
		const selection = readWorkspaceSelection(current.userId);
		if (!selection) return;
		const lifetime = new AbortController();
		let inFlight = false;
		const access = previous?.access;
		let hasAccess =
			!document.hidden &&
			previous?.userId === current.userId &&
			access?.tenantId === selection.tenantId &&
			access.membershipId === selection.membershipId &&
			untrack(() => !!data.destinations?.some((entry) => entry.tenantId === selection.tenantId));
		if (hasAccess) checked = { scope: current, access };
		async function recheck() {
			if (inFlight || document.hidden || !selection) return;
			inFlight = true;
			const request = new AbortController();
			const cancel = () => request.abort();
			lifetime.signal.addEventListener('abort', cancel, { once: true });
			const timeout = setTimeout(cancel, 8000);
			const result = await checkWorkspaceSelection(current.userId, { signal: request.signal });
			clearTimeout(timeout);
			lifetime.signal.removeEventListener('abort', cancel);
			inFlight = false;
			if (lifetime.signal.aborted) return;
			if (result.status === 'valid') {
				hasAccess = true;
				checked = { scope: current, access: result.workspace };
			} else {
				if (hasAccess) shortcutsState.isCommandPaletteOpen = false;
				hasAccess = false;
				checked = {
					scope: current,
					excluded: result.status === 'cleared' ? selection.tenantId : undefined
				};
				if (result.status === 'cleared' || result.status === 'none') lifetime.abort();
			}
		}
		void recheck();
		window.addEventListener('focus', recheck, { signal: lifetime.signal });
		document.addEventListener('visibilitychange', recheck, { signal: lifetime.signal });
		const timer = setInterval(recheck, 30000);
		lifetime.signal.addEventListener('abort', () => clearInterval(timer), { once: true });
		return () => lifetime.abort();
	});

	let workspaceLabel = $derived.by(() => {
		if (!navigation) return;
		const suffix = destinationLabels(data.destinations ?? []).get(navigation.tenantId);
		return suffix ? navigation.name + ' · ' + suffix : navigation.name;
	});
	let status = $derived(
		workspace?.permissions.includes('assistant.use') &&
			data.assistantAvailable &&
			data.assistantStatus?.membershipId === workspace.membershipId
			? data.assistantStatus
			: undefined
	);
	let destinations = $derived.by(() => {
		if (unavailable) return null;
		const excluded = page.params.tenantId ?? remembered?.excluded;
		if (!excluded || workspace || !data.destinations?.length) return data.destinations;
		// An unavailable workspace is not evidence that the account has no memberships.
		const others = data.destinations.filter((entry) => entry.tenantId !== excluded);
		return others.length ? others : null;
	});

	// Tear down the old controls and dialogs before asking Kit for a fresh server snapshot.
	$effect(() => {
		const current = workspace ?? single;
		if (!current) return;
		return watchWorkspace(current, () => {
			shortcutsState.isCommandPaletteOpen = false;
			invalidated = current;
			if (routeTenant) void tick().then(focusPage);
			void refreshAll();
		});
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

{#key data.user.id}
	<AssistantHost
		user={data.user}
		available={!!status}
		{status}
		tenantId={workspace?.tenantId}
		destinations={data.destinations}
		navigation={remembered?.access}
		excluded={remembered?.excluded}
		{workspaceLabel}
	>
		{#snippet shell(panel, resume)}
			<CommandPalette user={data.user} workspace={navigation} {workspaceLabel} />

			<Sidebar.Provider open={data.sidebarOpen} class="h-dvh overflow-clip">
				<AppSidebar user={data.user} workspace={navigation} {workspaceLabel} {destinations} />
				<Sidebar.Inset class="min-w-0">
					<Header user={data.user} {workspaceLabel} tenantId={navigation?.tenantId} />
					{#if !data.user.emailConfirmed}
						<EmailVerificationBanner />
					{/if}
					<!-- No desktop title bar: each page opens with its own PageHeader, and detail pages get a
		     breadcrumb trail above it. The canvas is full width, left-aligned up to a very wide cap, so tables and
		     operational views use the room; form pages keep their own reading width. -->
					<div
						id={MAIN_CONTENT_ID}
						tabindex="-1"
						class="flex min-h-0 flex-1 flex-col {page.route.id === '/(app)/t/[tenantId]/assistant'
							? 'overflow-hidden p-2 pb-[max(0.5rem,env(safe-area-inset-bottom,0px))] sm:p-4 lg:p-9'
							: 'overflow-y-auto overscroll-contain px-4 pt-5 pb-[max(4rem,calc(env(safe-area-inset-bottom,0px)+2rem))] sm:px-6 sm:pt-6 lg:px-9 lg:pt-9 2xl:px-12 2xl:pt-12'}"
					>
						{#if !page.params.tenantId}<ContentHeader />{/if}
						{#key page.url.pathname + (workspace?.membershipId ?? '')}
							<div class="mx-auto w-full max-w-[160rem]">
								{#if unavailable}
									<div class="space-y-4">
										<h1 class="text-xl font-semibold">{m.workspace_unavailable()}</h1>
										<Button variant="outline" onclick={() => window.location.reload()}>
											{m.workspace_reload()}
										</Button>
									</div>
								{:else}
									{@render children()}
								{/if}
							</div>
						{/key}
						{@render panel()}
					</div>
					{@render resume()}
				</Sidebar.Inset>
			</Sidebar.Provider>
		{/snippet}
	</AssistantHost>
{/key}
