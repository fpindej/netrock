<script lang="ts">
	import * as Dialog from '#lib/components/ui/dialog';
	import * as Alert from '#lib/components/ui/alert';
	import { Button } from '#lib/components/ui/button';
	import { Skeleton } from '#lib/components/ui/skeleton';
	import { toast } from '#lib/components/ui/sonner';
	import { CircleAlert, Loader2 } from '@lucide/svelte';
	import { createCooldown, type Cooldown } from '#lib/state';
	import type { AdminRole, RolePlacementOption, WorkspaceRole } from '#lib/types';
	import { getPlatformPlacements, type MovedRole } from '#lib/utils';
	import * as m from '#lib/paraglide/messages';
	import {
		getPlacementDialogLayout,
		getPlacementDialogUpdate,
		loadRolePlacements,
		submitRolePlacement,
		type WorkspacePlacement
	} from './role-placement';
	import RolePlacementPicker from './RolePlacementPicker.svelte';

	interface Props {
		open: boolean;
		/** The role to move; the dialog loads its places each time it opens. */
		role: MovedRole | null;
		/** The roles list, for the level names and the preview (display only). */
		catalog?: WorkspacePlacement;
		roles: AdminRole[] | WorkspaceRole[];
		/**
		 * The rate-limit cooldown of moves; the roles page shares one with its drag and drop, so
		 * a limit hit by either way of moving holds both.
		 */
		cooldown?: Cooldown;
	}

	let { open = $bindable(), role, roles, catalog, cooldown = createCooldown() }: Props = $props();

	let options = $state<RolePlacementOption[] | null>(null);
	let loadFailed = $state(false);
	let value = $state('');
	let isSaving = $state(false);
	let errorMessage = $state<string | undefined>(undefined);
	/** Whether the places and their preview show (else a loading, failed or empty state). */
	let showsPicker = $derived(role !== null && options !== null && options.length > 0);
	let layout = $derived(getPlacementDialogLayout({ error: !!errorMessage, picker: showsPicker }));

	/** Bumped on every load, so a slow response for an earlier open or role is dropped. */
	let loadToken = 0;
	/**
	 * Bumped each time the dialog opens or shows another role, so the outcome of a move saved
	 * before that never reaches the dialog on screen.
	 */
	let session = 0;

	/** Shows freshly loaded places (`null` when they failed) and clears the choice. */
	function showPlaces(loaded: RolePlacementOption[] | null) {
		options =
			loaded &&
			(catalog
				? loaded
				: getPlatformPlacements(
						loaded,
						roles.filter((role): role is AdminRole => 'scope' in role)
					));
		loadFailed = loaded === null;
		value = '';
	}

	async function load(roleId: string) {
		const token = ++loadToken;
		options = null;
		loadFailed = false;
		value = '';
		const loaded = await loadRolePlacements(roleId, catalog);
		if (token === loadToken) showPlaces(loaded);
	}

	/**
	 * The id alone restarts the dialog: a derived primitive, so a caller passing a new object for
	 * the same role (its page data reloaded after a move) does not reset a move in progress.
	 */
	let shownRoleId = $derived(role?.id);

	$effect(() => {
		const roleId = shownRoleId;
		if (open && roleId) {
			session++;
			errorMessage = undefined;
			isSaving = false;
			void load(roleId);
		}
	});

	let chosen = $derived(options && value !== '' ? options[Number(value)] : undefined);
	let roleName = $derived(role?.name ?? '');

	async function handleSubmit(e: Event) {
		e.preventDefault();
		const roleId = role?.id;
		if (!roleId || !chosen?.canPlace) return;
		const submitted = session;
		const submittedName = roleName;
		isSaving = true;
		errorMessage = undefined;
		const result = await submitRolePlacement(roleId, chosen, cooldown, catalog);
		const stillShown = submitted === session && open;
		if (submitted === session) isSaving = false;

		// The toasts name the moved role, so they show even when the dialog moved on.
		if (result.status === 'moved')
			toast.success(m.admin_roles_moveSuccess({ role: submittedName }));
		if (result.status === 'gone') toast.error(result.message);

		const update = getPlacementDialogUpdate(result, stillShown);
		switch (update.action) {
			case 'close':
				open = false;
				break;
			case 'showPlaces':
				// The places were out of date; these are the fresh ones, loaded with the roles list.
				loadToken++;
				errorMessage = update.message;
				showPlaces(update.options);
				break;
			case 'showError':
				errorMessage = update.message;
				break;
		}
	}
</script>

<Dialog.Root bind:open>
	<!-- The layout per state, including the two columns on a short landscape screen, is in
	     `getPlacementDialogLayout`. -->
	<Dialog.Content class={layout.content}>
		<Dialog.Header>
			<Dialog.Title>{m.admin_roles_moveTitle({ role: roleName })}</Dialog.Title>
			<Dialog.Description class={layout.description}>
				{catalog
					? m.workspace_roles_moveDescription({ role: roleName })
					: m.admin_roles_moveDescription({ role: roleName })}
			</Dialog.Description>
		</Dialog.Header>
		<form class={layout.form} onsubmit={handleSubmit}>
			{#if errorMessage}
				<Alert.Root variant="destructive" class={layout.alert}>
					<CircleAlert class="h-4 w-4" />
					<Alert.Description>{errorMessage}</Alert.Description>
				</Alert.Root>
			{/if}

			{#if showsPicker && role && options}
				<RolePlacementPicker
					{role}
					{roles}
					{options}
					bind:value
					disabled={isSaving}
					class="flex-1"
				/>
			{:else if options}
				<p class="text-sm text-muted-foreground">{m.admin_roles_moveNoPlaces()}</p>
			{:else if loadFailed}
				<div class="flex flex-col items-start gap-3 text-sm">
					<p class="text-muted-foreground">{m.admin_roles_moveLoadError()}</p>
					<Button
						variant="outline"
						type="button"
						class="min-h-11"
						onclick={() => role?.id && load(role.id)}
					>
						{m.admin_roles_moveRetry()}
					</Button>
				</div>
			{:else}
				<div class="space-y-2" aria-busy="true" aria-label={m.admin_roles_moveLoading()}>
					{#each [0, 1, 2, 3] as index (index)}
						<Skeleton class="h-11 w-full" />
					{/each}
				</div>
			{/if}

			<Dialog.Footer class={layout.footer}>
				<Button variant="outline" type="button" class="min-h-11" onclick={() => (open = false)}>
					{m.common_cancel()}
				</Button>
				<Button
					type="submit"
					class="min-h-11"
					disabled={!chosen?.canPlace || isSaving || cooldown.active}
				>
					{#if cooldown.active}
						{m.common_waitSeconds({ seconds: cooldown.remaining })}
					{:else}
						{#if isSaving}
							<Loader2 class="me-2 h-4 w-4 animate-spin" />
						{/if}
						{m.admin_roles_move()}
					{/if}
				</Button>
			</Dialog.Footer>
		</form>
	</Dialog.Content>
</Dialog.Root>
