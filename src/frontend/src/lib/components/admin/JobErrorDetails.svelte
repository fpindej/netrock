<script lang="ts">
	import { Button } from '#lib/components/ui/button';
	import * as Dialog from '#lib/components/ui/dialog';
	import { Copy } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';
	import { formatJobDate } from '#lib/utils/jobs.ts';
	import { copyJobError } from './job-error';

	interface Props {
		error: string;
		startedAt: string | null | undefined;
	}

	let { error, startedAt }: Props = $props();
</script>

<Dialog.Header>
	<Dialog.Title>{m.admin_jobDetail_errorTitle()}</Dialog.Title>
	<Dialog.Description>
		{m.admin_jobDetail_col_startedAt()}: {formatJobDate(startedAt)}
	</Dialog.Description>
</Dialog.Header>
<!-- svelte-ignore a11y_no_noninteractive_tabindex -->
<pre
	role="region"
	aria-label={m.admin_jobDetail_errorTitle()}
	tabindex="0"
	class="max-h-[min(24rem,calc(100dvh-14rem))] min-w-0 overflow-y-auto overscroll-contain rounded-md border bg-muted/40 p-3 font-mono text-xs wrap-anywhere whitespace-pre-wrap outline-none focus-visible:ring-2 focus-visible:ring-ring">{error}</pre>
<Dialog.Footer>
	<Button class="min-h-11 w-full sm:w-auto" onclick={() => copyJobError(error)}>
		<Copy aria-hidden="true" />
		{m.admin_jobDetail_copyError()}
	</Button>
</Dialog.Footer>
