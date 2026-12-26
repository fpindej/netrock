<script lang="ts">
	import { AssistantHost, AssistantTrigger } from '#lib/components/assistant';
	import * as Sidebar from '#lib/components/ui/sidebar';
	import type { User } from '#lib/types';
	import { MAIN_CONTENT_ID } from '#lib/utils/navigation-focus.ts';
	import AppSidebar from '../AppSidebar.svelte';
	import Header from '../Header.svelte';
	import ShortcutsHelp from '../ShortcutsHelp.svelte';

	interface Props {
		user: User;
		available?: boolean;
	}

	let { user, available = false }: Props = $props();
</script>

<!-- Test fixture: the (app) shell pieces the mobile drawer interacts with. -->
<AssistantHost {user} {available}>
	<Sidebar.Provider>
		<AppSidebar {user} />
		<Sidebar.Inset>
			<Header {user} />
			<div id={MAIN_CONTENT_ID} tabindex="-1">
				<h1>Current page</h1>
				<AssistantTrigger />
			</div>
		</Sidebar.Inset>
	</Sidebar.Provider>
	<ShortcutsHelp />
</AssistantHost>
