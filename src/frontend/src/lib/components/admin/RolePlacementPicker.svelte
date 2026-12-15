<script lang="ts">
	import * as RadioGroup from '#lib/components/ui/radio-group/index.ts';
	import { Label } from '#lib/components/ui/label/index.ts';
	import { Lock, MailWarning } from '@lucide/svelte';
	import type { AdminRole, RolePlacementOption } from '#lib/types/index.ts';
	import {
		cn,
		getPlacementGapContext,
		getPlacementLockLabel,
		getPlacementOptionLabel,
		getPlacementPreview,
		getPlacementRows,
		needsVerifiedHoldersHint,
		type MovedRole
	} from '#lib/utils/index.ts';
	import * as m from '#lib/paraglide/messages.js';

	interface Props {
		/** The role being moved. */
		role: MovedRole;
		/** The roles list, for the level names and the preview (display only). */
		roles: AdminRole[];
		/** The places from `GET /api/v1/admin/roles/{id}/placements`, highest first. */
		options: RolePlacementOption[];
		/** The index of the chosen option in `options`, as a string; empty when none is chosen. */
		value?: string;
		/** Disables the whole list, such as while a move is being saved. */
		disabled?: boolean;
		class?: string;
	}

	let {
		role,
		roles,
		options,
		value = $bindable(''),
		disabled = false,
		class: className
	}: Props = $props();

	const idPrefix = $props.id();

	let rows = $derived(getPlacementRows(options, roles, role));
	let chosen = $derived(value === '' ? undefined : options[Number(value)]);
	let preview = $derived(chosen?.canPlace ? getPlacementPreview(chosen, roles, role) : undefined);
	let verifiedHint = $derived(needsVerifiedHoldersHint(options));
</script>

<!-- The places as a radio group (arrow keys move between the open places) beside a plain-words
     preview. The list and the preview scroll on their own, so the dialog itself fits the viewport.
     They stack on a narrow portrait screen and sit side by side from md up. On a short landscape
     screen the wrapper steps aside (`contents`) and both join the Move dialog's form grid, which puts
     the list over the buttons and gives the preview its own full-height column. -->
<div
	class={cn(
		'flex min-h-0 flex-col gap-4 md:grid md:grid-cols-[minmax(0,1fr)_minmax(0,1fr)] md:grid-rows-[minmax(0,1fr)] landscape-short:contents',
		className
	)}
>
	<!-- relative: the sr-only spans inside are absolutely positioned; without it they resolve
	     against the dialog and stretch its scroll height. -->
	<RadioGroup.Root
		bind:value
		{disabled}
		aria-label={m.admin_roles_placementListLabel({ role: role.name })}
		class="relative min-h-24 flex-1 content-start gap-1 overflow-y-auto rounded-lg border p-1 md:min-h-0 landscape-short:min-h-24"
	>
		{#each rows as row (row.kind === 'option' ? row.index : 'above-you')}
			{#if row.kind === 'aboveYou'}
				<div
					class="flex min-h-11 items-start gap-3 rounded-md px-3 py-2 text-sm text-muted-foreground"
				>
					<Lock class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
					<p class="min-w-0 flex-1 break-words">
						{#if row.names.length > 0}
							<span class="block">{row.names.join(', ')}</span>
						{/if}
						<span class="block text-xs">{m.admin_roles_placementReasonAtOrAboveYou()}</span>
					</p>
				</div>
			{:else}
				{@const id = `${idPrefix}-place-${row.index}`}
				{@const lock = row.option.isCurrent ? undefined : getPlacementLockLabel(row.option)}
				{@const context = getPlacementGapContext(row.option, roles, role)}
				<!-- The label fills the row and wraps the radio, so the whole 44px row selects it. Below sm
				     the lock reason wraps to its own line under the label text (indented past the radio);
				     from sm up it sits beside the label. -->
				<div
					class={cn(
						'flex flex-wrap items-center gap-x-2 rounded-md pe-3 text-sm has-[[data-state=checked]]:bg-accent',
						!row.option.canPlace && 'text-muted-foreground'
					)}
				>
					<Label
						for={id}
						class={cn(
							'flex min-h-11 min-w-0 flex-1 flex-wrap items-center gap-x-3 gap-y-0.5 py-2 ps-3 font-normal break-words',
							row.option.canPlace ? 'cursor-pointer' : 'cursor-not-allowed'
						)}
					>
						<RadioGroup.Item
							{id}
							value={String(row.index)}
							disabled={!row.option.canPlace}
							aria-describedby={lock ? `${id}-reason` : undefined}
						/>
						<span
							class={cn(
								row.option.placement !== 'Above' &&
									row.option.placement !== 'Below' &&
									'font-medium'
							)}
						>
							{getPlacementOptionLabel(row.option, roles, role)}
						</span>
						{#if context}
							<span class="sr-only">{context}</span>
						{/if}
						{#if row.option.isCurrent}
							<span class="text-xs text-muted-foreground">{m.admin_roles_placementCurrent()}</span>
						{/if}
					</Label>
					{#if lock}
						<span
							id="{id}-reason"
							class="w-full ps-10 pb-2 text-xs break-words sm:w-auto sm:max-w-[45%] sm:ps-0 sm:pb-0 sm:text-end"
						>
							{lock}
						</span>
					{/if}
				</div>
			{/if}
		{/each}
	</RadioGroup.Root>

	<div
		class="min-h-16 space-y-3 overflow-y-auto text-sm md:min-h-0 landscape-short:col-start-2 landscape-short:row-span-2 landscape-short:min-h-16 landscape-short:space-y-2"
		aria-live="polite"
	>
		<h3 class="font-semibold">{m.admin_roles_placementPreviewTitle()}</h3>
		{#if preview}
			<p class="break-words">{preview.position}</p>
			{#if preview.outranks}
				<p class="break-words text-muted-foreground">{preview.outranks}</p>
			{/if}
			{#if preview.respacing}
				<p class="break-words text-muted-foreground">{preview.respacing}</p>
			{/if}
		{:else}
			<p class="text-muted-foreground">{m.admin_roles_placementPreviewEmpty()}</p>
		{/if}
		{#if verifiedHint}
			<p
				class="flex items-start gap-2 rounded-md bg-warning/10 px-3 py-2 break-words text-warning-foreground"
			>
				<MailWarning class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
				{m.admin_roles_placementVerifiedHint()}
			</p>
		{/if}
	</div>
</div>
