<script lang="ts">
	import * as Sidebar from '#lib/components/ui/sidebar';
	import type { User } from '#lib/types';
	import AppSidebar from '../AppSidebar.svelte';

	interface Props {
		user: User | null | undefined;
	}

	let { user }: Props = $props();
</script>

<!-- Test fixture: AppSidebar inside the provider whose context it reads. -->
<Sidebar.Provider>
	<AppSidebar {user} />
</Sidebar.Provider>
