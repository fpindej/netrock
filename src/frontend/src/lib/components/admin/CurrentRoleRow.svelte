<script lang="ts">
	import { Badge } from '#lib/components/ui/badge/index.ts';
	import { Button } from '#lib/components/ui/button/index.ts';
	import { Loader2, Lock, X } from '@lucide/svelte';
	import type { AssignedRole } from '#lib/types/index.ts';
	import {
		getCurrentRoleLockText,
		isPlatformScope,
		ROLE_STATUS_BADGE_VARIANTS
	} from '#lib/utils/index.ts';
	import * as m from '#lib/paraglide/messages.js';

	interface Props {
		role: AssignedRole;
		/** Whether this role's removal is in flight. */
		removing: boolean;
		/** Disables the Remove button, e.g. while a rate-limit cooldown runs. */
		disabled: boolean;
		onremove: (role: string) => void;
	}

	let { role, removing, disabled, onremove }: Props = $props();

	let name = $derived(role.name);
	let lockText = $derived(getCurrentRoleLockText(role));
</script>

<li class="flex min-h-14 flex-wrap items-center gap-x-3 gap-y-1 rounded-lg border bg-card p-2 ps-3">
	<div class="flex min-w-0 flex-1 flex-wrap items-center gap-x-2 gap-y-1">
		<span class="min-w-0 font-medium break-words">{name}</span>
		<Badge variant="outline" class="shrink-0 font-medium">
			{role.isSystem ? m.admin_roles_system() : m.admin_roles_custom()}
		</Badge>
		{#if isPlatformScope(role.scope)}
			<Badge variant="outline" class="shrink-0 font-medium">{m.admin_roles_platform()}</Badge>
		{/if}
	</div>
	{#if role.canRemove}
		<Button
			variant="outline"
			class="min-h-11 min-w-11 shrink-0"
			aria-label={m.admin_userDetail_removeRoleNamed({ role: name })}
			disabled={removing || disabled}
			onclick={() => onremove(name)}
		>
			{#if removing}
				<Loader2 class="h-4 w-4 animate-spin" aria-hidden="true" />
			{:else}
				<X class="h-4 w-4" aria-hidden="true" />
			{/if}
			{m.admin_userDetail_removeRole()}
		</Button>
	{:else}
		<!-- The lock pill, then a role-specific reason on a line of its own so a long reason never
		     squeezes the role name; account-level reasons are stated once above the list. -->
		<Badge variant={ROLE_STATUS_BADGE_VARIANTS.locked} class="shrink-0 gap-1">
			<Lock class="size-3.5" aria-hidden="true" />
			{m.admin_roles_locked()}
		</Badge>
		{#if lockText}
			<p class="basis-full text-xs break-words text-muted-foreground">{lockText}</p>
		{/if}
	{/if}
</li>
