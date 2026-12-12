<script lang="ts">
	import * as Dialog from '$lib/components/ui/dialog';
	import { Button } from '$lib/components/ui/button';
	import { Input } from '$lib/components/ui/input';
	import { Label } from '$lib/components/ui/label';
	import { FieldError } from '$lib/components/common';
	import { Loader2 } from '@lucide/svelte';
	import { browserClient, handleMutationError } from '$lib/api';
	import { toast } from '$lib/components/ui/sonner';
	import { invalidateAll } from '$app/navigation';
	import { createCooldown, createFieldShakes } from '$lib/state';
	import {
		buildCreateRoleBody,
		formatBuiltInTenantRoleRanks,
		getNewRoleRankLimit,
		isRankWithinLimit
	} from '$lib/utils';
	import type { AdminRole, CallerRoleAuthority } from '$lib/types';
	import * as m from '$lib/paraglide/messages';
	import { roleAuthorityErrorMessages } from './role-errors';
	import RoleRankHelp from './RoleRankHelp.svelte';

	interface Props {
		open: boolean;
		/** The roles list, for the built-in ranks the rank help text shows. */
		roles: AdminRole[];
		/**
		 * The caller authority, whose `newRoleRankRange` bounds the rank field, or null when it did
		 * not load: the field then takes any rank and the server alone checks it.
		 */
		authority: CallerRoleAuthority | null;
	}

	let { open = $bindable(), roles, authority }: Props = $props();

	let name = $state('');
	let description = $state('');
	let rank = $state<number | null>(0);
	let isCreating = $state(false);
	let fieldErrors = $state<Record<string, string>>({});
	const cooldown = createCooldown();
	const fieldShakes = createFieldShakes();

	function resetForm() {
		name = '';
		description = '';
		rank = 0;
		fieldErrors = {};
	}

	let builtInRanks = $derived(formatBuiltInTenantRoleRanks(roles));
	let rankLimit = $derived(getNewRoleRankLimit(authority));
	let rankHint = $derived.by(() => {
		if (!rankLimit) return undefined;
		const { min, max, hint } = rankLimit;
		if (hint === 'zeroOnly') return m.admin_roles_rankZeroOnly();
		if (hint === 'allowedCeiling') {
			// limitedByCeiling means the range ends right below the ceiling.
			return m.admin_roles_rankAllowedCeiling({
				min,
				max,
				ceiling: authority?.tenantRankCeiling ?? max + 1
			});
		}
		return m.admin_roles_rankAllowed({ min, max, rank: authority?.rank ?? 0 });
	});
	let rankDescribedBy = $derived(
		fieldErrors.rank ? 'role-rank-error role-rank-help' : 'role-rank-help'
	);

	async function handleCreate(e: Event) {
		e.preventDefault();
		if (!name.trim()) return;
		const request = buildCreateRoleBody({ name, description, rank });
		if (request.rankInvalid) {
			fieldErrors = { rank: m.admin_roles_rankInvalid() };
			fieldShakes.triggerFields(['rank']);
			return;
		}
		if (rankLimit && !isRankWithinLimit(request.body.rank ?? 0, rankLimit)) {
			fieldErrors = {
				rank: m.admin_roles_rankOutsideRange({ min: rankLimit.min, max: rankLimit.max })
			};
			fieldShakes.triggerFields(['rank']);
			return;
		}
		isCreating = true;
		fieldErrors = {};

		const { response, error } = await browserClient.POST('/api/v1/admin/roles', {
			body: request.body
		});

		isCreating = false;

		if (response.ok) {
			toast.success(m.admin_roles_createSuccess());
			resetForm();
			open = false;
			await invalidateAll();
		} else {
			handleMutationError(response, error, {
				cooldown,
				fallback: m.admin_roles_createError(),
				messagesByCode: roleAuthorityErrorMessages,
				onValidationError(errors) {
					fieldErrors = errors;
					fieldShakes.triggerFields(Object.keys(errors));
				}
			});
		}
	}
</script>

<Dialog.Root bind:open onOpenChange={(isOpen) => !isOpen && resetForm()}>
	<Dialog.Content>
		<Dialog.Header>
			<Dialog.Title>{m.admin_roles_createRole()}</Dialog.Title>
			<Dialog.Description>{m.admin_roles_createRoleDescription()}</Dialog.Description>
		</Dialog.Header>
		<!-- novalidate: the rank input keeps min/step for the spinner and mobile keyboard, but its
		     errors go through the translated field validation in handleCreate, as in RoleDetailsCard -->
		<form novalidate onsubmit={handleCreate}>
			<div class="space-y-4 py-4">
				<div>
					<!-- Name and rank share a row from sm up, so the dialog fits landscape phones -->
					<div class="grid grid-cols-1 gap-4 sm:grid-cols-[1fr_8rem]">
						<div>
							<Label for="role-name">{m.admin_roles_name()}</Label>
							<Input
								id="role-name"
								bind:value={name}
								placeholder={m.admin_roles_namePlaceholder()}
								maxlength={50}
								class={fieldShakes.class('name')}
								aria-invalid={!!fieldErrors.name}
								aria-describedby={fieldErrors.name ? 'role-name-error' : undefined}
							/>
							<FieldError id="role-name-error" message={fieldErrors.name} class="mt-1" />
						</div>
						<div>
							<Label for="role-rank">{m.admin_roles_rank()}</Label>
							<Input
								id="role-rank"
								type="number"
								inputmode="numeric"
								min={rankLimit?.min ?? 0}
								max={rankLimit?.max}
								step={1}
								readonly={rankLimit?.hint === 'zeroOnly'}
								bind:value={rank}
								class={fieldShakes.class('rank')}
								aria-invalid={!!fieldErrors.rank}
								aria-describedby={rankDescribedBy}
							/>
							<FieldError id="role-rank-error" message={fieldErrors.rank} class="mt-1" />
						</div>
					</div>
					{#if rankHint}
						<p id="role-rank-help" class="mt-1 text-xs text-muted-foreground">{rankHint}</p>
					{:else}
						<RoleRankHelp id="role-rank-help" {builtInRanks} />
					{/if}
				</div>
				<div>
					<Label for="role-description">{m.admin_roles_descriptionLabel()}</Label>
					<Input
						id="role-description"
						bind:value={description}
						placeholder={m.admin_roles_descriptionPlaceholder()}
						maxlength={200}
						class={fieldShakes.class('description')}
						aria-invalid={!!fieldErrors.description}
						aria-describedby={fieldErrors.description ? 'role-description-error' : undefined}
					/>
					<FieldError id="role-description-error" message={fieldErrors.description} class="mt-1" />
				</div>
			</div>
			<Dialog.Footer class="flex-col-reverse sm:flex-row">
				<Button variant="outline" type="button" onclick={() => (open = false)}>
					{m.common_cancel()}
				</Button>
				<Button type="submit" disabled={!name.trim() || isCreating || cooldown.active}>
					{#if cooldown.active}
						{m.common_waitSeconds({ seconds: cooldown.remaining })}
					{:else}
						{#if isCreating}
							<Loader2 class="me-2 h-4 w-4 animate-spin" />
						{/if}
						{m.admin_roles_createRole()}
					{/if}
				</Button>
			</Dialog.Footer>
		</form>
	</Dialog.Content>
</Dialog.Root>
