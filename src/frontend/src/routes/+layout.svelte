<script lang="ts">
	import { clearWorkspaceSelection } from '#lib/utils/workspace-navigation.ts';

	import '../styles/index.css';
	import 'flag-icons/css/flag-icons.min.css';
	import { onMount } from 'svelte';
	import { initTheme } from '#lib/state/theme.svelte.ts';
	import * as m from '#lib/paraglide/messages';
	import { Toaster, toast } from '#lib/components/ui/sonner';
	import * as Tooltip from '#lib/components/ui/tooltip';
	import { globalShortcuts } from '#lib/state/shortcuts.svelte.ts';
	import { afterNavigate, goto, refreshAll } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { routes } from '#lib/config';
	import { logout, createAuthMiddleware } from '#lib/auth';
	import { initBrowserAuth } from '#lib/api';
	import { initBackendMonitor } from '#lib/api/backend-monitor.ts';
	import { NavigationProgress, ShortcutsHelp } from '#lib/components/layout';
	import { registerFormDraft } from '#lib/components/auth';
	import { initHealthCheck } from '#lib/state';
	import { purgeFormEdits, removeLegacyFormDrafts } from '#lib/utils';
	import { focusPage, MAIN_CONTENT_ID, shouldFocusPage } from '#lib/utils/navigation-focus.ts';
	import { page } from '$app/state';

	let { children } = $props();

	$effect(() => {
		if (!page.data.user) clearWorkspaceSelection();
	});

	let canonicalUrl = $derived(page.url.origin + page.url.pathname);

	onMount(() => {
		// Older releases kept the registration draft (with email and phone) in localStorage
		// with no expiry. Remove it on every app start, not only when /register is opened.
		removeLegacyFormDrafts(['register-form-draft']);
		// Loading the names-only registration draft removes it if its TTL has passed, or
		// schedules its removal, so it never outlives the TTL on pages other than /register.
		registerFormDraft.load();
		purgeFormEdits();
		initBackendMonitor();
		initBrowserAuth(
			createAuthMiddleware(fetch, '', async () => {
				toast.error(m.auth_sessionExpired_title(), {
					description: m.auth_sessionExpired_description()
				});
				await refreshAll();
				await goto(resolve(routes.login));
			})
		);
		const cleanupTheme = initTheme();
		const cleanupHealth = initHealthCheck();
		return () => {
			cleanupTheme?.();
			cleanupHealth();
		};
	});

	afterNavigate((navigation) => {
		if (shouldFocusPage(navigation)) focusPage();
	});

	async function handleSettings() {
		await goto(resolve(routes.settings));
	}
</script>

<svelte:window
	use:globalShortcuts={{
		settings: handleSettings,
		logout: logout
	}}
/>

<a
	href="#{MAIN_CONTENT_ID}"
	class="sr-only focus:not-sr-only focus:fixed focus:start-[max(1rem,env(safe-area-inset-left,0px))] focus:top-[max(1rem,env(safe-area-inset-top,0px))] focus:z-50 focus:inline-flex focus:min-h-11 focus:items-center focus:rounded-md focus:border focus:bg-background focus:px-4 focus:text-sm focus:font-medium focus:text-foreground focus:shadow-lg"
>
	{m.common_skipToContent()}
</a>

<NavigationProgress />

<ShortcutsHelp />

<svelte:head>
	<title>{m.app_name()}</title>
	<meta name="description" content={m.meta_description()} />
	<link rel="canonical" href={canonicalUrl} />
	<meta property="og:type" content="website" />
	<meta property="og:site_name" content={m.app_name()} />
	<meta property="og:url" content={canonicalUrl} />
	<meta property="og:title" content={m.app_name()} />
	<meta property="og:description" content={m.meta_description()} />
	<meta name="twitter:card" content="summary" />
	<meta name="twitter:title" content={m.app_name()} />
	<meta name="twitter:description" content={m.meta_description()} />
</svelte:head>

<Tooltip.Provider>
	<Toaster />
	{@render children()}
</Tooltip.Provider>
