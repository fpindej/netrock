<script lang="ts">
	import * as Dialog from '../index';
</script>

<!-- Test fixture: an open dialog rendered in place, so a server render includes its content. -->
<Dialog.Root open={true}>
	<Dialog.Content portalProps={{ disabled: true }}>
		<Dialog.Title>Title</Dialog.Title>
	</Dialog.Content>
</Dialog.Root>
