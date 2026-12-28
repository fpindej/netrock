<script lang="ts">
	import type {
		User,
		AdminUser,
		AssistantStatus,
		WorkspaceAccess,
		WorkspaceAudit,
		WorkspaceAssistantPolicy,
		WorkspaceCatalog,
		WorkspaceDestination,
		WorkspaceRoles,
		WorkspaceMembers,
		OwnerOffer,
		WorkspaceInvitation,
		WorkspaceTransferReview,
		PendingWorkspaceInvitation
	} from '#lib/types';
	import { getLocale } from '#lib/paraglide/runtime';
	import WorkspaceChat from '../t/[tenantId]/assistant/+page.svelte';
	import WorkspaceDetails from '../t/[tenantId]/+page.svelte';
	import Profile from '../profile/+page.svelte';
	import Settings from '../settings/+page.svelte';
	import { page } from '$app/state';
	import Layout from '../+layout.svelte';
	import Home from '../dashboard/+page.svelte';
	import Workspaces from '../admin/workspaces/+page.svelte';
	import Users from '../admin/users/+page.svelte';

	interface Props {
		user: User;
		rows?: AdminUser[];
		catalog?: WorkspaceCatalog;
		workspace?: WorkspaceAccess;
		roles?: WorkspaceRoles | null;
		assistantPolicy?: WorkspaceAssistantPolicy | null;
		audit?: WorkspaceAudit | null;
		members?: WorkspaceMembers | null;
		transferReview?: WorkspaceTransferReview | null;
		pendingInvitations?: PendingWorkspaceInvitation[] | null;
		ownerOffers?: OwnerOffer[] | null;
		invitations?: WorkspaceInvitation[] | null;
		destinations?: WorkspaceDestination[] | null;
		assistantAvailable?: boolean;
		assistantStatus?: AssistantStatus;
	}
	let {
		user,
		catalog,
		rows,
		workspace,
		roles = null,
		assistantPolicy,
		audit,
		members,
		transferReview,
		pendingInvitations = [],
		ownerOffers = [],
		invitations = [],
		destinations = [],
		assistantStatus,
		assistantAvailable = false
	}: Props = $props();

	// Kit exposes the leaf load result to ancestor layouts via page.data.
	page.data = {
		get workspace() {
			return workspace;
		}
	};
	let data = $derived({
		user,
		sidebarOpen: true,
		ownerOffers,
		invitations,
		destinations,
		assistantAvailable,
		assistantStatus,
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
	{#if page.route.id === '/(app)/t/[tenantId]/assistant'}<WorkspaceChat
		/>{:else if catalog}<Workspaces
			data={{ ...data, catalog, pageNumber: 1, pageSize: 10 }}
		/>{:else if workspace}<WorkspaceDetails
			data={{
				...data,
				workspace,
				roles,
				audit: audit ?? null,
				filterMember: null,
				view:
					audit !== undefined
						? 'audit'
						: assistantPolicy !== undefined
							? 'assistant'
							: members !== undefined
								? 'members'
								: 'overview',
				assistantPolicy: assistantPolicy ?? null,
				members: members ?? null,
				transferReview:
					transferReview === undefined
						? { tenantId: workspace.tenantId, membershipId: workspace.membershipId, transfer: null }
						: transferReview,
				pendingInvitations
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
