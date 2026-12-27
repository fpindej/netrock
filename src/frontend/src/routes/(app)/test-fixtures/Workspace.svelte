<script lang="ts">
	import type {
		User,
		AdminUser,
		WorkspaceAccess,
		WorkspaceDestination,
		WorkspaceRoles,
		WorkspaceMembers,
		OwnerOffer
	} from '#lib/types';
	import { getLocale } from '#lib/paraglide/runtime';
	import WorkspaceDetails from '../t/[tenantId]/+page.svelte';
	import Profile from '../profile/+page.svelte';
	import Settings from '../settings/+page.svelte';
	import { page } from '$app/state';
	import Layout from '../+layout.svelte';
	import Home from '../dashboard/+page.svelte';
	import Users from '../admin/users/+page.svelte';

	interface Props {
		user: User;
		rows?: AdminUser[];
		workspace?: WorkspaceAccess;
		roles?: WorkspaceRoles | null;
		members?: WorkspaceMembers | null;
		ownerOffers?: OwnerOffer[] | null;
		destinations?: WorkspaceDestination[] | null;
		assistantAvailable?: boolean;
	}
	let {
		user,
		rows,
		workspace,
		roles = null,
		members,
		ownerOffers = [],
		destinations = [],
		assistantAvailable = false
	}: Props = $props();

	let data = $derived({
		user,
		sidebarOpen: true,
		ownerOffers,
		destinations,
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
	{#if workspace}<WorkspaceDetails
			data={{
				...data,
				workspace,
				roles,
				memberView: members !== undefined,
				members: members ?? null
			}}
			params={{ tenantId: workspace.tenantId }}
			form={null}
		/>{:else if page.url.pathname === '/profile'}<Profile
			{data}
		/>{:else if page.url.pathname === '/settings'}<Settings {data} />{:else if rows}
		<Users {data} />
	{:else}
		<Home {data} />
	{/if}
</Layout>
