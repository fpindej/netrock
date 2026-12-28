<script lang="ts">
	import { ChevronDown, SlidersHorizontal } from '@lucide/svelte';
	import { untrack } from 'svelte';
	import { FieldError } from '#lib/components/common';
	import { Button } from '#lib/components/ui/button';
	import * as Card from '#lib/components/ui/card';
	import { Input } from '#lib/components/ui/input';
	import { Label } from '#lib/components/ui/label';
	import * as Select from '#lib/components/ui/select';
	import * as m from '#lib/paraglide/messages';
	import {
		AUDIT_ACTIONS,
		AUDIT_TARGET_TYPES,
		getAuditActionLabel,
		getAuditTargetTypeLabel
	} from '#lib/utils/audit.ts';
	import {
		EMPTY_AUDIT_LOG_FILTERS,
		hasAuditLogFilters,
		isGuid,
		isRangeReversed,
		type AuditLogFilters
	} from '#lib/utils/audit-log.ts';

	interface Props {
		total?: number;
		/** The filters in the URL. The page re-creates the form when they change. */
		filters: AuditLogFilters;
		/** Called with valid filters; the page puts them in the URL. */
		onApply: (filters: AuditLogFilters) => void;
	}

	let { filters, onApply, total }: Props = $props();

	/** Select value for "no filter": bits-ui needs a non-empty value to show an item as chosen. */
	const ANY = 'any';

	// The form edits a copy; the page re-creates it with {#key} when the URL filters change
	const initial = untrack(() => ({ ...filters }));

	let action = $state(initial.action || ANY);
	let targetType = $state(initial.targetType || ANY);
	let actor = $state(initial.actor);
	let targetId = $state(initial.targetId);
	let from = $state(initial.from);
	let to = $state(initial.to);
	let submitted = $state(false);

	let draft = $derived<AuditLogFilters>({
		action: action === ANY ? '' : action,
		targetType: targetType === ANY ? '' : targetType,
		actor: actor.trim(),
		targetId: targetId.trim(),
		from,
		to
	});

	// Errors show once the user tries to apply, and for a reversed range from the URL at once
	let actorError = $derived(submitted && draft.actor !== '' && !isGuid(draft.actor));
	let targetIdError = $derived(submitted && draft.targetId !== '' && !isGuid(draft.targetId));
	let rangeError = $derived(isRangeReversed(draft));

	function apply(event: SubmitEvent): void {
		event.preventDefault();
		submitted = true;
		if (actorError || targetIdError || rangeError) return;
		onApply(draft);
	}

	function reset(): void {
		onApply({ ...EMPTY_AUDIT_LOG_FILTERS });
	}
</script>

<Card.Root>
	<details class="group" open={hasAuditLogFilters(filters)}>
		<summary
			class="flex cursor-pointer list-none items-center gap-2 rounded-xl p-4 text-sm font-medium hover:bg-muted/50 sm:px-6 [&::-webkit-details-marker]:hidden"
		>
			<SlidersHorizontal class="size-4 text-primary" aria-hidden="true" />
			<span>{m.audit_log_filters()}</span>
			{#if hasAuditLogFilters(filters)}<span
					class="rounded-full bg-primary px-2 text-xs text-primary-foreground"
				>
					<span class="sr-only">{m.audit_log_activeFilters()} </span>{Object.values(filters).filter(
						Boolean
					).length}
				</span>{/if}
			<span class="ms-auto font-normal text-muted-foreground" aria-hidden="true">
				{#if total !== undefined}{m.audit_log_totalEvents({ count: total })}{/if}
			</span>
			<ChevronDown
				aria-hidden="true"
				class="size-4 group-open:rotate-180 motion-safe:transition-disclosure"
			/>
		</summary>
		<Card.Content class="px-4 sm:px-6">
			<form class="space-y-4" onsubmit={apply} novalidate>
				<div class="grid grid-cols-1 gap-4 @min-[36rem]:grid-cols-2 @min-[54rem]:grid-cols-3">
					<div class="grid min-w-0 gap-2">
						<Label for="audit-action">{m.audit_log_filterAction()}</Label>
						<Select.Root type="single" bind:value={action}>
							<Select.Trigger id="audit-action" class="min-h-11 w-full">
								<span class="truncate">
									{action === ANY ? m.audit_log_filterAnyAction() : getAuditActionLabel(action)}
								</span>
							</Select.Trigger>
							<Select.Content
								class="max-h-[min(24rem,var(--bits-select-content-available-height))] overflow-y-auto"
							>
								<Select.Item value={ANY} label={m.audit_log_filterAnyAction()} class="min-h-11" />
								{#each AUDIT_ACTIONS as value (value)}
									<Select.Item {value} label={getAuditActionLabel(value)} class="min-h-11" />
								{/each}
							</Select.Content>
						</Select.Root>
					</div>

					<div class="grid min-w-0 gap-2">
						<Label for="audit-target-type">{m.audit_log_filterTargetType()}</Label>
						<Select.Root type="single" bind:value={targetType}>
							<Select.Trigger id="audit-target-type" class="min-h-11 w-full">
								<span class="truncate">
									{targetType === ANY
										? m.audit_log_filterAnyTarget()
										: getAuditTargetTypeLabel(targetType)}
								</span>
							</Select.Trigger>
							<Select.Content>
								<Select.Item value={ANY} label={m.audit_log_filterAnyTarget()} class="min-h-11" />
								{#each AUDIT_TARGET_TYPES as value (value)}
									<Select.Item {value} label={getAuditTargetTypeLabel(value)} class="min-h-11" />
								{/each}
							</Select.Content>
						</Select.Root>
					</div>

					<div class="grid min-w-0 gap-2">
						<Label for="audit-target-id">{m.audit_log_filterTargetId()}</Label>
						<Input
							id="audit-target-id"
							class="h-11 font-mono"
							autocomplete="off"
							spellcheck={false}
							bind:value={targetId}
							aria-invalid={targetIdError}
							aria-describedby={targetIdError ? 'audit-target-id-error' : undefined}
						/>
						<FieldError
							id="audit-target-id-error"
							message={targetIdError ? m.audit_log_invalidId() : undefined}
						/>
					</div>

					<div class="grid min-w-0 gap-2">
						<Label for="audit-actor">{m.audit_log_filterActor()}</Label>
						<Input
							id="audit-actor"
							class="h-11 font-mono"
							autocomplete="off"
							spellcheck={false}
							bind:value={actor}
							aria-invalid={actorError}
							aria-describedby={actorError ? 'audit-actor-error' : undefined}
						/>
						<FieldError
							id="audit-actor-error"
							message={actorError ? m.audit_log_invalidId() : undefined}
						/>
					</div>

					<div class="grid min-w-0 gap-2">
						<Label for="audit-from">{m.audit_log_filterFrom()}</Label>
						<Input
							id="audit-from"
							type="date"
							class="h-11"
							max={to || undefined}
							bind:value={from}
							aria-invalid={rangeError}
							aria-describedby={rangeError ? 'audit-range-error' : undefined}
						/>
					</div>

					<div class="grid min-w-0 gap-2">
						<Label for="audit-to">{m.audit_log_filterTo()}</Label>
						<Input
							id="audit-to"
							type="date"
							class="h-11"
							min={from || undefined}
							bind:value={to}
							aria-invalid={rangeError}
							aria-describedby={rangeError ? 'audit-range-error' : undefined}
						/>
						<FieldError
							id="audit-range-error"
							message={rangeError ? m.audit_log_invalidRange() : undefined}
						/>
					</div>
				</div>

				<div class="flex flex-col gap-2 sm:flex-row sm:justify-end">
					{#if hasAuditLogFilters(filters)}
						<Button
							type="button"
							variant="outline"
							class="min-h-11 w-full sm:w-auto"
							onclick={reset}
						>
							{m.audit_log_reset()}
						</Button>
					{/if}
					<Button type="submit" class="min-h-11 w-full sm:w-auto">{m.audit_log_apply()}</Button>
				</div>
			</form>
		</Card.Content>
	</details>
</Card.Root>
