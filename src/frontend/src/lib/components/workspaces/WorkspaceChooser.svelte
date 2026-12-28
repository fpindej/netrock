<script lang="ts">
	import { resolve } from '$app/paths';
	import { adminRoutes } from '#lib/config';
	import * as Dialog from '#lib/components/ui/dialog';
	import { Input } from '#lib/components/ui/input';
	import * as m from '#lib/paraglide/messages';
	import type { WorkspaceDestination } from '#lib/types';
	import { destinationLabels } from './destination-labels';
	import WorkspaceChoice from './WorkspaceChoice.svelte';

	interface Props {
		open: boolean;
		destinations: WorkspaceDestination[] | null;
		directory: boolean;
		selected?: string;
	}
	let { open = $bindable(), destinations, directory, selected }: Props = $props();
	const labels = $derived(destinationLabels(destinations ?? []));
	let query = $state('');
	let search = $state<HTMLInputElement | null>(null);
	const filtered = $derived(
		(destinations ?? []).filter((item) =>
			[item.name, labels.get(item.tenantId) ?? '']
				.join(' ')
				.normalize()
				.toLowerCase()
				.includes(query.trim().normalize().toLowerCase())
		)
	);
</script>

<Dialog.Root
	bind:open
	onOpenChange={(value) => {
		if (!value) query = '';
	}}
>
	<Dialog.Content
		onOpenAutoFocus={(event) => {
			if (search) {
				event.preventDefault();
				search.focus();
			}
		}}
	>
		<Dialog.Header><Dialog.Title>{m.workspace_choose()}</Dialog.Title></Dialog.Header>
		<Input
			type="search"
			bind:ref={search}
			bind:value={query}
			aria-label={m.workspace_filter()}
			placeholder={m.workspace_filter()}
		/>
		<ul class="max-h-[50dvh] space-y-1 overflow-y-auto p-1">
			{#each filtered as destination (destination.tenantId)}
				<li>
					<a
						class="flex min-h-11 items-center gap-2 rounded-md px-2 text-sm hover:bg-muted focus-visible:ring-2 focus-visible:ring-ring aria-current:bg-muted"
						href={resolve(`t/${destination.tenantId}`)}
						data-sveltekit-reload
						data-sveltekit-preload-data="false"
						aria-current={destination.tenantId === selected ? 'page' : undefined}
					>
						<WorkspaceChoice
							{destination}
							reference={labels.get(destination.tenantId)}
							active={destination.tenantId === selected}
						/>
					</a>
				</li>
			{:else}
				<li class="p-3 text-sm text-muted-foreground">{m.commandPalette_noResults()}</li>
			{/each}
		</ul>
		{#if directory}
			<Dialog.Close>
				{#snippet child({ props })}
					<a
						{...props}
						class="inline-flex min-h-11 items-center border-t text-sm font-medium hover:underline"
						href={resolve(adminRoutes.workspaces.path)}
					>
						{m.nav_workspaceDirectory()}
					</a>
				{/snippet}
			</Dialog.Close>
		{/if}
	</Dialog.Content>
</Dialog.Root>
