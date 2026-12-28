<script lang="ts">
	import { TriangleAlert, LockKeyhole } from '@lucide/svelte';
	import * as Select from '#lib/components/ui/select';
	import * as m from '#lib/paraglide/messages';
	import type { Selection } from './assistant-funding';
	import { modelGroups, sourceName, type ModelOption } from './assistant-models';

	interface Props {
		options: Selection[];
		index: number;
		disabled: boolean;
		bound: boolean;
		placeholder: string;
		expensive: (option: ModelOption) => boolean;
		choose: (index: number) => void;
	}
	let { options, index, disabled, bound, placeholder, expensive, choose }: Props = $props();
	const groups = $derived(modelGroups(options));
	const current = $derived(options[index]);
	const name = $derived(
		groups.flatMap((group) => group.options).find((row) => row.index === index)?.name
	);
	const uid = $props.id();
	function identity(choice: Selection) {
		return JSON.stringify([
			choice.provider,
			choice.model,
			choice.fundingSource,
			choice.credentialRevision
		]);
	}
</script>

<Select.Root
	type="single"
	value={current ? identity(current) : ''}
	disabled={disabled || bound || !options.length}
	onValueChange={(value) => {
		const next = options.findIndex((choice) => identity(choice) === value);
		if (next >= 0) choose(next);
	}}
>
	<Select.Trigger
		aria-label={m.admin_assistant_modelLabel()}
		aria-describedby={uid}
		title={current ? current.provider + ' / ' + current.model : placeholder}
		class="h-auto min-h-11 w-fit min-w-0 shrink gap-2 rounded-xl border-0 bg-muted/70 px-2.5 py-1 text-start text-sm hover:bg-muted disabled:opacity-100"
	>
		{#if bound}<LockKeyhole class="size-3.5 shrink-0" aria-hidden="true" />{/if}
		<span id={uid} class="!block min-w-0">
			{#if current}
				<span class="block truncate font-medium">{name}</span>
				<span class="flex flex-wrap items-center gap-1 text-xs text-muted-foreground">
					{sourceName(current.fundingSource)}
					{#if expensive(current)}<TriangleAlert
							class="size-3.5 shrink-0"
							aria-hidden="true"
						/>{m.assistant_model_expensive()}{/if}
				</span>
			{:else}<span class="block truncate">{placeholder}</span>{/if}
		</span>
	</Select.Trigger>
	<Select.Content
		side="top"
		align="start"
		sideOffset={6}
		collisionPadding={12}
		class="max-h-[min(20rem,var(--bits-select-content-available-height))] w-[min(19rem,calc(100vw-2.5rem))] overflow-y-auto overscroll-contain rounded-xl shadow-lg"
	>
		{#each groups as group (JSON.stringify([group.provider, group.source]))}
			<Select.Group>
				<Select.GroupHeading
					class="flex items-center justify-between gap-2 px-2 py-2 text-xs font-medium text-muted-foreground"
				>
					<bdi class="min-w-0 wrap-anywhere">{group.provider}</bdi>
					<span class="shrink-0">{sourceName(group.source)}</span>
				</Select.GroupHeading>
				{#each group.options as row (row.id)}
					<Select.Item
						value={identity(options[row.index]!)}
						label={row.name}
						title={row.id}
						aria-label={[
							row.name,
							expensive(options[row.index]!) ? m.assistant_model_expensive() : '',
							group.provider,
							sourceName(group.source)
						]
							.filter(Boolean)
							.join(' ')
							.trim()}
						class="min-h-11 justify-between gap-2 rounded-lg"
					>
						<bdi class="min-w-0 wrap-anywhere">{row.name}</bdi>
						{#if expensive(options[row.index]!)}
							<span class="inline-flex shrink-0 items-center gap-1 text-xs text-muted-foreground">
								<TriangleAlert class="size-3.5" aria-hidden="true" />{m.assistant_model_expensive()}
							</span>
						{/if}
					</Select.Item>
				{/each}
			</Select.Group>
		{/each}
	</Select.Content>
</Select.Root>
