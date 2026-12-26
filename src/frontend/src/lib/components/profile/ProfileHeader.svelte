<script lang="ts">
	import * as Avatar from '#lib/components/ui/avatar';
	import { Button } from '#lib/components/ui/button';
	import { AvatarDialog } from '#lib/components/profile';
	import type { User } from '#lib/types';
	import * as m from '#lib/paraglide/messages';
	import { Camera } from '@lucide/svelte';

	interface Props {
		user: User | null | undefined;
	}

	let { user }: Props = $props();

	let avatarDialogOpen = $state(false);
	let avatarVersion = $state(Date.now());

	// Computed display name
	const displayName = $derived.by(() => {
		const first = user?.firstName;
		const last = user?.lastName;
		if (first || last) {
			return [first, last].filter(Boolean).join(' ');
		}
		return user?.username ?? m.common_user();
	});

	// Avatar URL with cache-busting (version bumps after upload/remove via refreshAll)
	const avatarUrl = $derived(
		user?.hasAvatar ? `/api/users/${user.id}/avatar?v=${avatarVersion}` : null
	);

	// Bump version when the dialog closes (avatar may have changed)
	$effect(() => {
		if (!avatarDialogOpen) {
			avatarVersion = Date.now();
		}
	});

	// Computed initials for avatar
	const initials = $derived.by(() => {
		const first = user?.firstName;
		const last = user?.lastName;
		if (first && last) {
			return `${first[0]}${last[0]}`.toUpperCase();
		}
		if (first) {
			return first.substring(0, 2).toUpperCase();
		}
		return user?.username.substring(0, 2).toUpperCase() ?? 'ME';
	});
</script>

<div class="flex flex-col items-center gap-4 sm:flex-row">
	<button
		type="button"
		class="group relative h-24 w-24 shrink-0 cursor-pointer rounded-full focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 focus-visible:outline-none"
		aria-label={avatarUrl ? m.profile_avatar_change() : initials + ' ' + m.profile_avatar_change()}
		onclick={() => (avatarDialogOpen = true)}
	>
		<!-- Subtle glow on hover -->
		<div
			class="absolute inset-0 rounded-full bg-primary/20 opacity-0 blur-xl transition-opacity duration-300 group-hover:opacity-100"
		></div>
		<Avatar.Root
			class="relative h-24 w-24 ring-2 ring-border transition-all group-hover:ring-primary/50"
		>
			{#if avatarUrl}
				<Avatar.Image src={avatarUrl} alt={displayName} />
			{/if}
			<Avatar.Fallback class="text-lg">
				{initials}
			</Avatar.Fallback>
		</Avatar.Root>
		<!-- Camera overlay on hover -->
		<div
			class="absolute inset-0 flex items-center justify-center rounded-full bg-foreground/50 opacity-0 transition-opacity duration-200 group-hover:opacity-100"
		>
			<Camera class="text-background" size={24} />
		</div>
	</button>
	<div class="flex max-w-full min-w-0 flex-col gap-1 text-center wrap-anywhere sm:text-start">
		<h3 class="text-base font-semibold">{displayName}</h3>

		<Button
			variant="outline"
			size="sm"
			class="mt-2 min-h-11 w-full sm:w-fit"
			onclick={() => (avatarDialogOpen = true)}
		>
			{m.profile_avatar_change()}
		</Button>
		<AvatarDialog
			bind:open={avatarDialogOpen}
			hasAvatar={user?.hasAvatar}
			{avatarUrl}
			{displayName}
			{initials}
		/>
	</div>
</div>
