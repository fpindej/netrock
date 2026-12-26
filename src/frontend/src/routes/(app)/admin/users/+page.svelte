<script lang="ts">
	import { beforeNavigate, goto } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { page } from '$app/state';
	import { SvelteURLSearchParams } from 'svelte/reactivity';
	import { PageHeader } from '#lib/components/common';
	import * as Card from '#lib/components/ui/card';
	import { Input } from '#lib/components/ui/input';
	import { Button } from '#lib/components/ui/button';
	import { UserTable, Pagination, CreateUserDialog } from '#lib/components/admin';
	import { Search, UserPlus } from '@lucide/svelte';
	import { hasPermission, Permissions } from '#lib/utils';
	import * as m from '#lib/paraglide/messages';
	import type { PageData } from './$types';

	let { data }: { data: PageData } = $props();

	let searchInput = $derived(data.search);
	let searchTimeout: ReturnType<typeof setTimeout>;
	let inviteDialogOpen = $state(false);

	beforeNavigate(() => clearTimeout(searchTimeout));

	let canManageUsers = $derived(hasPermission(data.user, Permissions.Users.Manage));
	let piiMasked = $derived(!hasPermission(data.user, Permissions.Users.ViewPii));
	let searchLabel = $derived(
		piiMasked ? m.admin_users_searchByNamePlaceholder() : m.admin_users_searchPlaceholder()
	);

	// page.url.pathname is already resolved - no need to pass through resolve()
	function handleSearch(value: string) {
		clearTimeout(searchTimeout);
		searchTimeout = setTimeout(() => {
			const params = new SvelteURLSearchParams(page.url.search);
			if (value) {
				params.set('search', value);
			} else {
				params.delete('search');
			}
			params.delete('page');
			const query = params.toString();
			// reset: false keeps focus in the search box (and the scroll position) while typing
			// eslint-disable-next-line svelte/no-navigation-without-resolve -- page.url.pathname is already resolved
			goto(`${page.url.pathname}${query ? `?${query}` : ''}`, {
				replace: true,
				reset: false
			});
		}, 300);
	}

	function handlePageChange(newPage: number) {
		const params = new SvelteURLSearchParams(page.url.search);
		params.set('page', String(newPage));
		// eslint-disable-next-line svelte/no-navigation-without-resolve -- page.url.pathname is already resolved
		goto(`${page.url.pathname}?${params.toString()}`, { replace: true, reset: false });
	}
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.meta_adminUsers_title() })}</title>
	<meta name="description" content={m.meta_adminUsers_description()} />
</svelte:head>

<div class="workspace-canvas">
	<PageHeader title={m.admin_users_title()} description={m.admin_users_description()}>
		{#snippet actions()}
			{#if canManageUsers}
				<Button class="min-h-11 w-full sm:w-auto" onclick={() => (inviteDialogOpen = true)}>
					<UserPlus class="me-2 h-4 w-4" />
					{m.admin_users_inviteUser()}
				</Button>
			{/if}
		{/snippet}
	</PageHeader>
	<Card.Root class="@container overflow-hidden">
		<div class="flex flex-col gap-3 border-b p-4 @lg:flex-row @lg:items-center @lg:justify-between">
			<div class="relative w-full @lg:max-w-md">
				<Search class="absolute start-3 top-1/2 h-4 w-4 -translate-y-1/2 text-muted-foreground" />
				<Input
					type="search"
					placeholder={searchLabel}
					aria-label={searchLabel}
					class="h-11 ps-9"
					value={searchInput}
					oninput={(e) => {
						searchInput = e.currentTarget.value;
						handleSearch(searchInput);
					}}
				/>
			</div>

			{#if data.pending}
				<div class="flex flex-wrap items-center gap-2">
					<p class="text-sm text-muted-foreground" role="status">
						{m.home_pending({ count: data.users.totalCount })}
					</p>
					<Button
						variant="link"
						href={resolve('admin/users') +
							(data.search
								? '?' + new SvelteURLSearchParams({ search: data.search }).toString()
								: '')}
						class="min-h-11"
					>
						{m.admin_users_showAll()}
					</Button>
				</div>
			{:else}
				<p class="text-sm text-muted-foreground" role="status">
					{m.admin_users_totalUsers({ count: data.users.totalCount })}
				</p>{/if}
		</div>
		{#if data.pending && canManageUsers && data.users.totalCount > 0}
			<p class="px-4 pt-3 text-sm text-muted-foreground">{m.admin_userDetail_invitationHelp()}</p>
		{/if}
		<Card.Content class="p-0">
			<UserTable users={data.users.items} {piiMasked} />
		</Card.Content>
	</Card.Root>

	<Pagination
		pageNumber={data.users.pageNumber}
		totalPages={data.users.totalPages}
		onPageChange={handlePageChange}
	/>
</div>

{#if canManageUsers}
	<CreateUserDialog bind:open={inviteDialogOpen} userId={data.user.id} />
{/if}
