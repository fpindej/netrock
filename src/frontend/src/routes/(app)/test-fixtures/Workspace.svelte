<script lang="ts">
	import type { User, AdminUser } from '#lib/types';
	import { getLocale } from '#lib/paraglide/runtime';
	import Layout from '../+layout.svelte';
	import Home from '../dashboard/+page.svelte';
	import Users from '../admin/users/+page.svelte';

	let { user, rows }: { user: User; rows?: AdminUser[] } = $props();

	let data = $derived({
		user,
		sidebarOpen: true,
		backendError: null,
		hadSession: true,
		locale: getLocale(),
		apiUrl: undefined,
		search: '',
		users: {
			items: rows ?? [],
			totalCount: rows?.length ?? 0,
			pageSize: 50,
			hasNextPage: false,
			hasPreviousPage: false,
			pageNumber: 1,
			totalPages: 1
		}
	});
</script>

<Layout {data}>
	{#if rows}
		<Users {data} />
	{:else}
		<Home {data} />
	{/if}
</Layout>
