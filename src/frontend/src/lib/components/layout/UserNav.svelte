<script lang="ts">
	import * as Avatar from '#lib/components/ui/avatar/index.ts';
	import { Button } from '#lib/components/ui/button/index.ts';
	import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
	import { goto } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { routes } from '#lib/config/index.ts';
	import * as m from '#lib/paraglide/messages.js';
	import type { User } from '#lib/types/index.ts';
	import { getShortcutSymbol, ShortcutAction } from '#lib/state/shortcuts.svelte.ts';
	import { logout } from '#lib/auth/index.ts';

	interface Props {
		user: User | null | undefined;
	}

	let { user }: Props = $props();

	// Avatar URL - stable until user object changes via refreshAll
	const avatarUrl = $derived(user?.hasAvatar ? `/api/users/${user.id}/avatar` : null);

	function getInitials(name: string) {
		return name
			.split(' ')
			.map((n) => n[0])
			.join('')
			.toUpperCase()
			.slice(0, 2);
	}
</script>

<DropdownMenu.Root>
	<DropdownMenu.Trigger>
		{#snippet child({ props })}
			<Button variant="ghost" size="icon" class="min-h-11 min-w-11 rounded-full" {...props}>
				<Avatar.Root class="h-7 w-7">
					{#if avatarUrl}
						<Avatar.Image src={avatarUrl} alt={user?.username || m.common_user()} />
					{/if}
					<Avatar.Fallback>{getInitials(user?.username || m.common_user())}</Avatar.Fallback>
				</Avatar.Root>
			</Button>
		{/snippet}
	</DropdownMenu.Trigger>
	<DropdownMenu.Content class="w-56" align="end">
		<DropdownMenu.Label class="font-normal">
			<div class="flex flex-col space-y-1">
				<p class="text-sm leading-none font-medium">{user?.username}</p>
			</div>
		</DropdownMenu.Label>
		<DropdownMenu.Separator />
		<DropdownMenu.Group>
			<DropdownMenu.Item onclick={() => goto(resolve(routes.profile))}>
				{m.nav_profile()}
			</DropdownMenu.Item>
			<DropdownMenu.Item onclick={() => goto(resolve(routes.settings))}>
				{m.nav_settings()}
				<DropdownMenu.Shortcut>{getShortcutSymbol(ShortcutAction.Settings)}</DropdownMenu.Shortcut>
			</DropdownMenu.Item>
		</DropdownMenu.Group>
		<DropdownMenu.Separator />
		<DropdownMenu.Item onclick={logout}>
			{m.nav_logout()}
			<DropdownMenu.Shortcut>{getShortcutSymbol(ShortcutAction.Logout)}</DropdownMenu.Shortcut>
		</DropdownMenu.Item>
	</DropdownMenu.Content>
</DropdownMenu.Root>
