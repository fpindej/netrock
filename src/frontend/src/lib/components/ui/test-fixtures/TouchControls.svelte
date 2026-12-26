<script lang="ts">
	import * as Select from '../select';
	import * as Menu from '../dropdown-menu';
	import * as Command from '../command';
	import { Input } from '../input';
	import { Button } from '../button';
</script>

<Button>Save</Button>
<Input />
<Input type="file" />
<Select.Root type="single" open>
	<Select.Trigger>Select</Select.Trigger>
	<Select.Content><Select.Item value="one">One</Select.Item></Select.Content>
</Select.Root>
<Menu.Root open>
	<Menu.Content portalProps={{ disabled: true }}>
		<Menu.Item>One</Menu.Item>
		<Menu.CheckboxItem>Two</Menu.CheckboxItem>
		<Menu.RadioGroup>
			<Menu.RadioItem value="three">Three</Menu.RadioItem>
		</Menu.RadioGroup>
		<Menu.Sub><Menu.SubTrigger>More</Menu.SubTrigger></Menu.Sub>
	</Menu.Content>
</Menu.Root>
<Command.Root>
	<Command.List>
		<Command.Item value="search">Search</Command.Item>
	</Command.List>
</Command.Root>
