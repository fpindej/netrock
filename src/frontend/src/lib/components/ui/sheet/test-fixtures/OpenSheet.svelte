<script lang="ts">
	import * as Sheet from '../index';
</script>

<!-- Test fixture: an open sheet rendered in place, so a server render includes its content. -->
<Sheet.Root open={true}>
	<Sheet.Content portalProps={{ disabled: true }}>
		<Sheet.Title>Title</Sheet.Title>
	</Sheet.Content>
</Sheet.Root>
