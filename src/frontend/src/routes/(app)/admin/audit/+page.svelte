<script lang="ts">
	import { goto } from '$app/navigation';
	import { page } from '$app/state';
	import { PageHeader } from '#lib/components/common';
	import * as Card from '#lib/components/ui/card';
	import { AuditLogFilters, AuditLogList, Pagination } from '#lib/components/admin';
	import {
		hasAuditLogFilters,
		hasPermission,
		Permissions,
		toAuditLogSearch,
		type AuditLogFilters as Filters
	} from '#lib/utils';
	import * as m from '#lib/paraglide/messages';
	import type { PageData } from './$types';

	let { data }: { data: PageData } = $props();

	let linkUsers = $derived(hasPermission(data.user, Permissions.Users.View));
	let filtered = $derived(hasAuditLogFilters(data.filters));

	// page.url.pathname is already resolved - no need to pass through resolve()
	function navigate(search: string, replace: boolean): void {
		// eslint-disable-next-line svelte/no-navigation-without-resolve -- page.url.pathname is already resolved
		void goto(`${page.url.pathname}${search}`, { replace, reset: !replace });
	}

	// A filter change starts again at the first page and is its own history entry, so Back undoes
	// it; a page change replaces the entry and keeps focus and scroll, like the users list
	function applyFilters(filters: Filters): void {
		navigate(toAuditLogSearch(filters), false);
	}

	function handlePageChange(newPage: number): void {
		navigate(toAuditLogSearch(data.filters, newPage), true);
	}
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.meta_adminAudit_title() })}</title>
	<meta name="description" content={m.meta_adminAudit_description()} />
</svelte:head>

<div class="space-y-6">
	<PageHeader title={m.audit_log_title()} description={m.audit_log_description()} />

	<!-- Re-created when the URL filters change, so Back and Clear reset the form -->
	{#key toAuditLogSearch(data.filters)}
		<AuditLogFilters filters={data.filters} onApply={applyFilters} />
	{/key}

	<div class="flex justify-end">
		<p class="text-sm text-muted-foreground" aria-live="polite">
			{m.audit_log_totalEvents({ count: data.events.totalCount })}
		</p>
	</div>

	<Card.Root>
		<Card.Content class="p-4 sm:p-6">
			<AuditLogList events={data.events.items} {filtered} {linkUsers} />
		</Card.Content>
	</Card.Root>

	<Pagination
		pageNumber={data.events.pageNumber}
		totalPages={data.events.totalPages}
		onPageChange={handlePageChange}
	/>
</div>
