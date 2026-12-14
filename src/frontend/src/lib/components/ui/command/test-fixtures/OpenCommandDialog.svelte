<script lang="ts">
	import * as Command from '../index';
</script>

<!-- Test fixture: an open command dialog rendered in place, so a server render includes its content. -->
<Command.Dialog
	open={true}
	title="Title"
	description="Description"
	portalProps={{ disabled: true }}
>
	<Command.Input placeholder="Search" />
</Command.Dialog>
