<script lang="ts">
	import type { User, AssistantStatus } from '#lib/types';
	import { getLocale } from '#lib/paraglide/runtime';
	import Layout from '../+layout.svelte';
	import Home from '../dashboard/+page.svelte';

	let { user, status }: { user: User; status: AssistantStatus } = $props();
	let data = $derived({
		user,
		sidebarOpen: true,
		ownerOffers: [],
		invitations: [],
		destinations: [],
		assistantAvailable: status.isAvailable,
		assistantStatus: status,
		backendError: null,
		hadSession: false,
		locale: getLocale(),
		apiUrl: undefined
	});
</script>

<Layout {data}><Home {data} /></Layout>
