<script lang="ts">
	import * as m from '#lib/paraglide/messages';
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.assistant_help_title() })}</title>
</svelte:head>
<!-- The layout keeps the conversation mounted when expanding or returning. -->
<h1 class="sr-only">{m.assistant_help_title()}</h1>
