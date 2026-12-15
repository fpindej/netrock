<script lang="ts">
	import { Button } from '#lib/components/ui/button/index.ts';
	import * as m from '#lib/paraglide/messages.js';

	interface Props {
		/** Whether the next page is in flight; disables the button and shows the loading label. */
		loading: boolean;
		onclick: () => void;
	}

	let { loading, onclick }: Props = $props();
</script>

<!-- "Show older events" for the audit timelines (admin trail, settings activity log): a default-size action button at the 44px touch target. -->
<div class="mt-4 flex justify-center">
	<Button variant="outline" class="min-h-11 w-full sm:w-auto" {onclick} disabled={loading}>
		{loading ? m.audit_timeline_loading() : m.audit_timeline_loadMore()}
	</Button>
</div>
