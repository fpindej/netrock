<script lang="ts">
	import * as Select from '#lib/components/ui/select/index.ts';
	import type { AssignableRole } from '#lib/types/index.ts';
	import AssignRoleOptions from '../AssignRoleOptions.svelte';

	interface Props {
		roles: AssignableRole[];
		callerRank: number;
	}

	let { roles, callerRank }: Props = $props();
</script>

<!-- Test fixture: the assign list opened, so a server render includes its options. -->
<Select.Root type="single" open={true}>
	<Select.Trigger>roles</Select.Trigger>
	<Select.Content>
		<AssignRoleOptions {roles} {callerRank} />
	</Select.Content>
</Select.Root>
