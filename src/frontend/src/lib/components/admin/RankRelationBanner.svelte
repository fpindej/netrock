<script lang="ts">
	import * as Alert from '#lib/components/ui/alert';
	import { ReadOnlyNotice } from '#lib/components/common';
	import { CircleCheck } from '@lucide/svelte';
	import type { UserRoleAssignment } from '#lib/types';
	import { getRankRelationCopy } from '#lib/utils';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		assignment: UserRoleAssignment;
	}

	let { assignment }: Props = $props();

	let copy = $derived(getRankRelationCopy(assignment));
</script>

{#if copy.tone === 'outranks'}
	<Alert.Root variant="success" role="note">
		<CircleCheck class="h-4 w-4" aria-hidden="true" />
		<div class="min-w-0 break-words">
			<Alert.Title class="leading-snug font-semibold">{copy.title}</Alert.Title>
			{#if copy.body}
				<Alert.Description>{copy.body}</Alert.Description>
			{/if}
		</div>
	</Alert.Root>
	{#if copy.noPermissions}
		<ReadOnlyNotice message={m.admin_userDetail_outrankNoPermissions()} />
	{/if}
{:else}
	<ReadOnlyNotice variant="dashed" title={copy.title} message={copy.body} />
{/if}
