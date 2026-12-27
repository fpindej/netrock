<script lang="ts">
	import { EntityId } from '#lib/components/common';
	import { onDestroy } from 'svelte';
	import { refreshAll } from '$app/navigation';
	import { browserClient, getErrorCode, handleMutationError } from '#lib/api';
	import { createCooldown } from '#lib/state';
	import { Pagination } from '#lib/components/admin';
	import { Button } from '#lib/components/ui/button';
	import * as Dialog from '#lib/components/ui/dialog';
	import { Input } from '#lib/components/ui/input';
	import { Label } from '#lib/components/ui/label';
	import { toast } from '#lib/components/ui/sonner';
	import type { AdminUser, WorkspaceEntry } from '#lib/types';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		entry: WorkspaceEntry | null;
		withdraw: boolean;
		trigger: HTMLElement;
		actorId: string;
		onDismiss: () => void;
	}

	let { entry, withdraw, trigger, actorId, onDismiss }: Props = $props();
	type Candidate = Pick<AdminUser, 'id' | 'email'>;
	let name = $state('');
	let query = $state('');
	let results = $state<Candidate[] | null>(null);
	let nominee = $state<Candidate | null>(null);
	let searching = $state(false);
	let pageNumber = $state(1);
	let totalPages = $state(1);
	let pending = $state(false);
	let open = $state(true);
	const lifetime = new AbortController();
	onDestroy(() => lifetime.abort());
	const cooldown = createCooldown();
	const action = $derived(
		withdraw
			? m.workspace_catalog_withdraw()
			: !entry
				? m.workspace_catalog_create()
				: entry.offerId
					? m.workspace_catalog_replace()
					: entry.status === 'Pending'
						? m.workspace_catalog_nominate()
						: m.workspace_catalog_recover()
	);

	async function search(page = 1) {
		if (searching || !query.trim() || cooldown.active) return;
		searching = true;
		results = null;
		try {
			const { data, response, error } = await browserClient.GET('/api/v1/admin/users', {
				params: { query: { search: query.trim(), pageNumber: page, pageSize: 10 } },
				signal: lifetime.signal
			});
			if (!open || lifetime.signal.aborted) return;
			if (!response.ok || !data) {
				handleMutationError(response, error, {
					cooldown,
					fallback: m.serverError_failedToLoadUsers()
				});
				return;
			}
			pageNumber = page;
			totalPages = data.totalPages;
			results = data.items
				.filter((u) => u.id !== actorId && u.emailConfirmed && !u.isLockedOut)
				.map(({ id, email }) => ({ id, email }));
		} catch {
			if (open && !lifetime.signal.aborted) toast.error(m.serverError_failedToLoadUsers());
		} finally {
			searching = false;
		}
	}

	function write() {
		const signal = lifetime.signal;
		if (withdraw && entry?.offerId)
			return browserClient.POST('/api/v1/admin/workspaces/{id}/owner-offers/cancel', {
				params: { path: { id: entry.id } },
				body: { expectedOfferId: entry.offerId },
				signal
			});
		if (!nominee || withdraw) throw new Error('Missing nomination');
		const nomineeUserId = nominee.id;
		if (!entry)
			return browserClient.POST('/api/v1/admin/workspaces', {
				body: { name: name.trim(), nomineeUserId },
				signal
			});
		return browserClient.POST('/api/v1/admin/workspaces/{id}/owner-offers', {
			params: { path: { id: entry.id } },
			body: { nomineeUserId, expectedOfferId: entry.offerId },
			signal
		});
	}

	async function confirm(event: SubmitEvent) {
		event.preventDefault();
		if (pending || cooldown.active || (!withdraw && !nominee) || (!entry && !name.trim())) return;
		pending = true;
		try {
			const { response, error } = await write();
			if (lifetime.signal.aborted) return;
			if (response.status === (withdraw ? 204 : 201))
				toast.success(withdraw ? m.workspace_catalog_withdrawn() : m.workspace_catalog_sent());
			else {
				handleMutationError(response, error, { cooldown, fallback: m.workspace_unknown() });
				if (
					response.status === 400 ||
					response.status === 429 ||
					getErrorCode(error) === 'workspace_change_busy' ||
					getErrorCode(error) === 'workspace_sign_in_required'
				)
					return;
			}
		} catch {
			if (lifetime.signal.aborted) return;
			toast.error(m.workspace_unknown());
		} finally {
			pending = false;
		}
		open = false;
		await refreshAll();
	}
</script>

<Dialog.Root
	{open}
	onOpenChange={(value) => {
		if (!pending) open = value;
	}}
	onOpenChangeComplete={(value) => {
		if (!value) onDismiss();
	}}
>
	<Dialog.Content
		showCloseButton={!pending}
		escapeKeydownBehavior={pending ? 'ignore' : 'close'}
		interactOutsideBehavior={pending ? 'ignore' : 'close'}
		onCloseAutoFocus={(event) => {
			if (trigger.isConnected) {
				event.preventDefault();
				trigger.focus();
			}
		}}
	>
		<Dialog.Header>
			<Dialog.Title class="pe-5">{action}</Dialog.Title>
			<Dialog.Description class="wrap-anywhere">
				{withdraw
					? m.workspace_catalog_withdraw_hint()
					: !entry || entry.status === 'Pending'
						? m.workspace_catalog_creation_hint()
						: m.workspace_catalog_recovery_hint()}
				{#if !withdraw && entry?.offerId}
					{m.workspace_catalog_replace_hint()}{/if}
			</Dialog.Description>
		</Dialog.Header>
		{#if entry}
			<div class="min-w-0 text-sm wrap-anywhere">
				<p class="font-semibold">{entry.name}</p>
				<EntityId label={m.workspace_id()} value={entry.id} />
			</div>
		{:else}
			<div class="space-y-2">
				<Label for="new-workspace">{m.workspace_name()}</Label>
				<Input
					id="new-workspace"
					bind:value={name}
					maxlength={128}
					disabled={pending}
					required
					form="confirm-offer"
				/>
			</div>
		{/if}
		{#if !withdraw}
			{#if nominee}
				<div
					class="flex min-w-0 flex-wrap items-center justify-between gap-2 rounded-lg border p-3 text-sm"
				>
					<div class="min-w-0 wrap-anywhere">
						<p><bdi>{nominee.email}</bdi></p>
						<EntityId label={m.admin_userDetail_userId()} value={nominee.id} />
					</div>
					<Button
						variant="link"
						disabled={pending}
						onclick={() => {
							nominee = null;
							results = null;
							query = '';
						}}
					>
						{m.workspace_catalog_change()}
					</Button>
				</div>
			{:else}
				<form
					onsubmit={(e) => {
						e.preventDefault();
						void search();
					}}
					class="min-w-0 space-y-2"
					autocomplete="off"
				>
					<Label for="workspace-nominee">{m.workspace_catalog_recipient()}</Label>
					<div class="flex flex-wrap gap-2">
						<Input
							id="workspace-nominee"
							type="search"
							class="min-w-32 flex-1"
							maxlength={100}
							disabled={searching}
							bind:value={query}
							oninput={() => (results = null)}
							placeholder={m.admin_users_searchPlaceholder()}
						/>
						<Button
							type="submit"
							variant="outline"
							disabled={!query.trim() || searching || cooldown.active}
						>
							{m.workspace_catalog_find()}
						</Button>
					</div>
					<div aria-live="polite">
						{#if results}
							<ul class="divide-y">
								{#each results as candidate (candidate.id)}
									<li>
										<Button
											variant="ghost"
											class="h-auto min-h-11 w-full justify-start text-start whitespace-normal"
											onclick={() => {
												nominee = candidate;
												results = null;
											}}
										>
											<span class="min-w-0 wrap-anywhere">
												<bdi>{candidate.email}</bdi>
												{#if results.some((other) => other.id !== candidate.id && other.email === candidate.email)}
													<bdi dir="ltr" class="block font-mono text-xs text-muted-foreground">
														{candidate.id}
													</bdi>
												{/if}
											</span>
										</Button>
									</li>
								{:else}
									<li class="py-2 text-sm text-muted-foreground">
										{totalPages > 1 ? m.workspace_catalog_filtered() : m.workspace_catalog_none()}
									</li>
								{/each}
							</ul>
							<Pagination {pageNumber} {totalPages} onPageChange={(n) => void search(n)} />
						{/if}
					</div>
				</form>
			{/if}
		{/if}
		<form id="confirm-offer" onsubmit={confirm}>
			<Dialog.Footer>
				<Button variant="outline" disabled={pending} onclick={() => (open = false)}>
					{m.common_cancel()}
				</Button>
				<Button
					type="submit"
					variant={withdraw ? 'destructive' : 'default'}
					disabled={pending ||
						cooldown.active ||
						(!withdraw && !nominee) ||
						(!entry && !name.trim())}
				>
					{cooldown.active ? m.common_waitSeconds({ seconds: cooldown.remaining }) : action}
				</Button>
			</Dialog.Footer>
		</form>
	</Dialog.Content>
</Dialog.Root>
