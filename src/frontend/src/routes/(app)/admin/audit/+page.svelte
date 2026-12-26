<script lang="ts">
	import { Button } from '#lib/components/ui/button';
	import { goto, refreshAll } from '$app/navigation';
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
	let retrying = $state(false);
	async function retry() {
		retrying = true;
		try {
			await refreshAll();
		} catch {
			// A navigation failure leaves the existing error and retry control in place.
		} finally {
			retrying = false;
		}
	}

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

<div class="workspace-canvas">
	<PageHeader title={m.audit_log_title()} description={m.audit_log_description()} />

	<p class="sr-only" aria-live="polite" aria-atomic="true">
		{#if data.events}{m.audit_log_totalEvents({ count: data.events.totalCount })}{/if}
	</p>

	<!-- Re-created when the URL filters change, so Back and Clear reset the form -->
	{#key toAuditLogSearch(data.filters)}
		<AuditLogFilters
			total={data.events?.totalCount}
			filters={data.filters}
			onApply={applyFilters}
		/>
	{/key}

	<Card.Root>
		<Card.Content class="p-4 sm:p-6">
			{#if data.events}
				<AuditLogList events={data.events.items} {filtered} {linkUsers} />
			{:else}
				<div class="flex flex-wrap items-center justify-between gap-3 text-sm">
					<p role="alert">{m.serverError_failedToLoadAuditLog()}</p>
					<Button class="min-h-11" variant="outline" onclick={retry} disabled={retrying}>
						{m.audit_timeline_retry()}
					</Button>
				</div>
			{/if}
		</Card.Content>
	</Card.Root>

	{#if data.events}
		<Pagination
			pageNumber={data.events.pageNumber}
			totalPages={data.events.totalPages}
			onPageChange={handlePageChange}
		/>
	{/if}
</div>
