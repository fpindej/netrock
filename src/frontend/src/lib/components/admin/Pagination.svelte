<script lang="ts">
	import * as PaginationUI from '#lib/components/ui/pagination';
	import { ChevronLeft, ChevronRight } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		pageNumber: number;
		totalPages: number;
		onPageChange: (page: number) => void;
	}

	let { pageNumber, totalPages, onPageChange }: Props = $props();
</script>

{#if totalPages > 1}
	<div class="@container">
		<!-- Separate roots: arrow keys stall on page links that are only hidden with CSS -->
		<PaginationUI.Root
			class="@xl:hidden"
			aria-label={m.admin_pagination_label()}
			count={totalPages * 10}
			perPage={10}
			page={pageNumber}
			{onPageChange}
		>
			<PaginationUI.Content class="w-full justify-between">
				<PaginationUI.Item>
					<PaginationUI.PrevButton class="size-11" aria-label={m.admin_pagination_previousPage()}>
						<ChevronLeft class="size-4" />
					</PaginationUI.PrevButton>
				</PaginationUI.Item>
				<PaginationUI.Item
					class="text-center text-sm font-medium"
					aria-live="polite"
					aria-current="page"
				>
					{m.admin_pagination_pageOf({ page: pageNumber, total: totalPages })}
				</PaginationUI.Item>
				<PaginationUI.Item>
					<PaginationUI.NextButton class="size-11" aria-label={m.admin_pagination_nextPage()}>
						<ChevronRight class="size-4" />
					</PaginationUI.NextButton>
				</PaginationUI.Item>
			</PaginationUI.Content>
		</PaginationUI.Root>

		<PaginationUI.Root
			class="hidden @xl:flex"
			aria-label={m.admin_pagination_label()}
			count={totalPages * 10}
			perPage={10}
			page={pageNumber}
			{onPageChange}
			siblingCount={1}
		>
			{#snippet children({ pages })}
				<PaginationUI.Content>
					<PaginationUI.Item>
						<PaginationUI.PrevButton
							class="min-h-11"
							aria-label={m.admin_pagination_previousPage()}
						>
							<ChevronLeft class="size-4" />
							<span>{m.admin_pagination_previous()}</span>
						</PaginationUI.PrevButton>
					</PaginationUI.Item>

					{#each pages as page (page.key)}
						<PaginationUI.Item>
							{#if page.type === 'page'}
								<PaginationUI.Link
									class="size-11"
									aria-label={m.admin_pagination_page({ page: page.value })}
									{page}
									isActive={page.value === pageNumber}
								/>
							{:else}
								<PaginationUI.Ellipsis />
							{/if}
						</PaginationUI.Item>
					{/each}

					<PaginationUI.Item>
						<PaginationUI.NextButton class="min-h-11" aria-label={m.admin_pagination_nextPage()}>
							<span>{m.admin_pagination_next()}</span>
							<ChevronRight class="size-4" />
						</PaginationUI.NextButton>
					</PaginationUI.Item>
				</PaginationUI.Content>
			{/snippet}
		</PaginationUI.Root>
	</div>
{/if}
