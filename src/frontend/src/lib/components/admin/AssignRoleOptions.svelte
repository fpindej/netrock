<script lang="ts">
	import * as Select from '#lib/components/ui/select/index.ts';
	import { CircleCheck, Lock, MapPin } from '@lucide/svelte';
	import type { AssignableRole } from '#lib/types/index.ts';
	import {
		cn,
		getAssignableRoleText,
		isPlatformScope,
		splitAssignableRoles
	} from '#lib/utils/index.ts';
	import * as m from '#lib/paraglide/messages.js';

	interface Props {
		/** Every role the user does not hold, in the server's order, each with `canAssign`. */
		roles: AssignableRole[];
		/** The caller's rank, from the role assignment; places the "Your level" divider only, never shown. */
		callerRank: number;
	}

	let { roles, callerRank }: Props = $props();

	let groups = $derived(splitAssignableRoles(roles, callerRank));
</script>

<!-- The options of the assign list, rendered inside its Select.Content. -->

{#snippet option(role: AssignableRole)}
	<Select.Item
		value={role.name}
		label={role.name}
		disabled={!role.canAssign}
		class="min-h-11 data-[disabled]:opacity-100"
	>
		<div class="flex min-w-0 flex-1 flex-col gap-0.5">
			<div class="flex min-w-0 items-center gap-2">
				<span
					class={cn('min-w-0 truncate font-medium', !role.canAssign && 'text-muted-foreground')}
				>
					{role.name}
				</span>
				<span class="ms-auto shrink-0 text-xs text-muted-foreground">
					{role.isSystem ? m.admin_roles_system() : m.admin_roles_custom()}{isPlatformScope(
						role.scope
					)
						? `, ${m.admin_roles_platform()}`
						: ''}
				</span>
			</div>
			<span
				class={cn(
					'flex min-w-0 items-start gap-1 text-xs',
					role.canAssign ? 'font-medium text-foreground' : 'text-muted-foreground'
				)}
			>
				<!-- The icon carries the success color: success-colored small text is below AA on the
				     light theme, as in the success Alert. -->
				{#if role.canAssign}
					<CircleCheck
						class="mt-px h-3.5 w-3.5 shrink-0 text-success dark:text-success-foreground"
						aria-hidden="true"
					/>
				{:else}
					<Lock class="mt-px h-3.5 w-3.5 shrink-0" aria-hidden="true" />
				{/if}
				<!-- Wraps rather than truncates: a disabled option takes no pointer, so no tooltip
				     could show a cut-off reason. -->
				<span class="min-w-0 break-words">{getAssignableRoleText(role)}</span>
			</span>
		</div>
	</Select.Item>
{/snippet}

{#if groups.atOrAbove.length > 0}
	<Select.Group>
		{#each groups.atOrAbove as role (role.id)}
			{@render option(role)}
		{/each}
	</Select.Group>
{/if}
{#if groups.below.length > 0}
	<Select.Group>
		<!-- ps-8 lines the pin up with the option names, past the check indicator. -->
		<Select.GroupHeading
			class="flex items-center gap-2 py-1.5 ps-8 pe-2 text-xs font-semibold text-foreground"
		>
			<MapPin class="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
			<!-- The heading names the group for screen readers: the roles below the caller, not the
			     caller's own level, which a RankEqualsCaller option above already reads as. -->
			<span class="shrink-0" aria-hidden="true">{m.admin_roles_legendYourLevel()}</span>
			<span class="sr-only">{m.admin_userDetail_belowYourLevel()}</span>
			<span class="h-px flex-1 bg-foreground/60" aria-hidden="true"></span>
		</Select.GroupHeading>
		{#each groups.below as role (role.id)}
			{@render option(role)}
		{/each}
	</Select.Group>
{/if}
