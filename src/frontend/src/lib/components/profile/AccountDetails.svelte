<script lang="ts">
	import { EntityId } from '#lib/components/common';
	import * as Card from '#lib/components/ui/card';
	import { Badge } from '#lib/components/ui/badge';
	import { User as UserIcon, Shield } from '@lucide/svelte';
	import { InfoItem, ProfileHeader } from '#lib/components/profile';
	import type { User } from '#lib/types';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		user: User | null | undefined;
	}

	let { user }: Props = $props();
</script>

<Card.Root>
	<Card.Header>
		<Card.Title>{m.profile_account_title()}</Card.Title>
		<Card.Description>{m.profile_account_description()}</Card.Description>
	</Card.Header>
	<Card.Content class="divide-y">
		<div class="pb-5"><ProfileHeader {user} /></div>
		<InfoItem icon={UserIcon} label={m.profile_account_userId()}>
			{#if user?.id}<EntityId value={user.id} label={m.profile_account_userId()} />{/if}
		</InfoItem>

		<InfoItem icon={Shield} label={m.profile_account_roles()}>
			<div class="mt-1 flex flex-wrap gap-2">
				{#each user?.roles || [] as role (role)}
					<Badge variant="secondary" class="max-w-full wrap-anywhere whitespace-normal">
						{role}
					</Badge>
				{:else}
					<span>{m.profile_account_noRoles()}</span>
				{/each}
			</div>
		</InfoItem>
	</Card.Content>
</Card.Root>
