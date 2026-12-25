<script lang="ts">
	import * as Tooltip from '#lib/components/ui/tooltip';
	import type { AdminUser } from '#lib/types';
	import UserTable from '../UserTable.svelte';

	interface Props {
		users: AdminUser[];
	}

	let { users }: Props = $props();
</script>

<Tooltip.Provider>
	<UserTable {users} piiMasked />
</Tooltip.Provider>
