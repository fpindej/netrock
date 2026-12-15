<script lang="ts">
	import { goto } from '$app/navigation';
	import { page } from '$app/state';
	import { SvelteURLSearchParams } from 'svelte/reactivity';
	import { PageHeader } from '#lib/components/common/index.ts';
	import * as Card from '#lib/components/ui/card/index.ts';
	import { Input } from '#lib/components/ui/input/index.ts';
	import { Button } from '#lib/components/ui/button/index.ts';
	import { UserTable, Pagination, CreateUserDialog } from '#lib/components/admin/index.ts';
	import { Search, UserPlus } from '@lucide/svelte';
	import { hasPermission, Permissions } from '#lib/utils/index.ts';
	import * as m from '#lib/paraglide/messages.js';
	import type { PageData } from './$types';

	let { data }: { data: PageData } = $props();

	let searchInput = $state(data.search);
	let searchTimeout: ReturnType<typeof setTimeout>;
	let inviteDialogOpen = $state(false);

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
		goto(`${page.url.pathname}?${params.toString()}`, { replace: true });
	}
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.meta_adminUsers_title() })}</title>
	<meta name="description" content={m.meta_adminUsers_description()} />
</svelte:head>

<div class="space-y-6">
	<PageHeader title={m.admin_users_title()} description={m.admin_users_description()} />

	<div class="flex flex-col gap-4 sm:flex-row sm:items-center sm:justify-between">
		<div class="relative max-w-sm flex-1">
			<Search class="absolute start-3 top-1/2 h-4 w-4 -translate-y-1/2 text-muted-foreground" />
			<Input
				type="search"
				placeholder={searchLabel}
				aria-label={searchLabel}
				class="ps-9"
				value={searchInput}
				oninput={(e) => {
					searchInput = e.currentTarget.value;
					handleSearch(searchInput);
				}}
			/>
		</div>
		<div class="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-end">
			<p class="text-sm text-muted-foreground">
				{m.admin_users_totalUsers({ count: data.users.totalCount })}
			</p>
			{#if canManageUsers}
				<Button class="min-h-11 w-full sm:w-auto" onclick={() => (inviteDialogOpen = true)}>
					<UserPlus class="me-2 h-4 w-4" />
					{m.admin_users_inviteUser()}
				</Button>
			{/if}
		</div>
	</div>

	<Card.Root>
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
	<CreateUserDialog bind:open={inviteDialogOpen} />
{/if}
