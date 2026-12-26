<script lang="ts">
	import type { User, AdminUser } from '#lib/types';
	import { getLocale } from '#lib/paraglide/runtime';
	import Profile from '../profile/+page.svelte';
	import Settings from '../settings/+page.svelte';
	import { page } from '$app/state';
	import Layout from '../+layout.svelte';
	import Home from '../dashboard/+page.svelte';
	import Users from '../admin/users/+page.svelte';

	interface Props {
		user: User;
		rows?: AdminUser[];
		assistantAvailable?: boolean;
	}
	let { user, rows, assistantAvailable = false }: Props = $props();

	let data = $derived({
		user,
		sidebarOpen: true,
		assistantAvailable,
		backendError: null,
		hadSession: true,
		locale: getLocale(),
		apiUrl: undefined,
		search: '',
		pending: false,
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
	{#if page.url.pathname === '/profile'}<Profile
			{data}
		/>{:else if page.url.pathname === '/settings'}<Settings {data} />{:else if rows}
		<Users {data} />
	{:else}
		<Home {data} />
	{/if}
</Layout>
