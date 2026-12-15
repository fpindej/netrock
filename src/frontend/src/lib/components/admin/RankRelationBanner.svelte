<script lang="ts">
	import * as Alert from '#lib/components/ui/alert/index.ts';
	import { ReadOnlyNotice } from '#lib/components/common/index.ts';
	import { CircleCheck } from '@lucide/svelte';
	import type { UserRoleAssignment } from '#lib/types/index.ts';
	import { getRankRelationCopy } from '#lib/utils/index.ts';
	import * as m from '#lib/paraglide/messages.js';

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
