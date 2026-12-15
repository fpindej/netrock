<script lang="ts">
	import * as Sidebar from '#lib/components/ui/sidebar/index.ts';
	import {
		AppSidebar,
		Header,
		ContentHeader,
		CommandPalette
	} from '#lib/components/layout/index.ts';
	import { EmailVerificationBanner } from '#lib/components/auth/index.ts';
	import { page } from '$app/state';
	import { refreshAll } from '$app/navigation';
	import { healthState } from '#lib/state/index.ts';

	let { children, data } = $props();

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
</script>

<CommandPalette user={data.user} />

<Sidebar.Provider open={data.sidebarOpen} class="h-dvh overflow-hidden">
	<AppSidebar user={data.user} />
	<Sidebar.Inset>
		<Header user={data.user} />
		<ContentHeader />
		{#if !data.user.emailConfirmed}
			<EmailVerificationBanner />
		{/if}
		<div
			class="flex flex-1 flex-col gap-4 overflow-y-auto overscroll-contain p-4 pb-[max(4rem,calc(env(safe-area-inset-bottom,0px)+2rem))] lg:gap-6 lg:p-6 lg:pb-[max(4rem,calc(env(safe-area-inset-bottom,0px)+2rem))]"
		>
			{#key page.url.pathname}
				<div
					class="mx-auto w-full max-w-7xl motion-safe:duration-300 motion-safe:animate-in motion-safe:fade-in motion-safe:slide-in-from-bottom-4"
				>
					{@render children()}
				</div>
			{/key}
		</div>
	</Sidebar.Inset>
</Sidebar.Provider>
